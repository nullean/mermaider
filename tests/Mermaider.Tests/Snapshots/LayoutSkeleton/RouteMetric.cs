using Mermaider.Models;

namespace Mermaider.Tests.Snapshots.LayoutSkeleton;

/// <summary>
/// How cleanly lines run, measured on the finished routes with no allowances:
/// <list type="bullet">
/// <item><b>Overlaps</b>: pairs of edges with parallel runs less than 7px apart that share more than 6px of length.</item>
/// <item><b>Short ends</b>: a line that turns less than <see cref="MinEnd"/> px after it leaves a box, or before it arrives (the arrowhead and the corner need that room).</item>
/// <item><b>Early crossings</b>: edges that leave one box, or arrive at one, and cross within <see cref="Near"/> px (along either line) of it.</item>
/// </list>
/// </summary>
internal static class RouteMetric
{
	internal const double MinEnd = 20;
	internal const double Near = 80;

	internal sealed record Result(int Overlaps, int ShortEnds, int EarlyCrossings, int Crossings = 0);

	private readonly record struct Seg(double X0, double Y0, double X1, double Y1)
	{
		internal bool Horizontal => Math.Abs(Y0 - Y1) < 0.5;
		internal bool Vertical => Math.Abs(X0 - X1) < 0.5;
		internal double Length => Math.Abs(X1 - X0) + Math.Abs(Y1 - Y0);
	}

	private static List<Seg> Segments(PositionedEdge e)
	{
		// drop repeated points so a straight line with a spare midpoint is still one segment
		var pts = new List<(double X, double Y)>();
		foreach (var p in e.Points)
		{
			if (pts.Count == 0 || Math.Abs(pts[^1].X - p.X) > 0.5 || Math.Abs(pts[^1].Y - p.Y) > 0.5)
				pts.Add((p.X, p.Y));
		}

		var segs = new List<Seg>();
		for (var i = 0; i + 1 < pts.Count; i++)
		{
			var s = new Seg(pts[i].X, pts[i].Y, pts[i + 1].X, pts[i + 1].Y);
			// merge collinear neighbours
			if (segs.Count > 0 && ((segs[^1].Horizontal && s.Horizontal) || (segs[^1].Vertical && s.Vertical)))
				segs[^1] = segs[^1] with { X1 = s.X1, Y1 = s.Y1 };
			else
				segs.Add(s);
		}

		return segs;
	}

	internal static Result Measure(PositionedGraph g) => Run(g, null);

	internal static IReadOnlyList<string> Describe(PositionedGraph g)
	{
		var lines = new List<string>();
		Run(g, lines);
		return lines;
	}

	private static Result Run(PositionedGraph g, List<string>? report)
	{
		var segs = g.Edges.Select(Segments).ToList();
		int overlaps = 0, shortEnds = 0, early = 0, crossings = 0;

		for (var i = 0; i < g.Edges.Count; i++)
		{
			var s = segs[i];
			if (s.Count < 2)
				continue;
			if (s[0].Length < MinEnd - 0.5)
			{
				shortEnds++;
				report?.Add($"short-end: {Name(g, i)} turns {s[0].Length:0.#}px after leaving {g.Edges[i].Source}");
			}

			if (s[^1].Length < MinEnd - 0.5)
			{
				shortEnds++;
				report?.Add($"short-end: {Name(g, i)} turns {s[^1].Length:0.#}px before arriving at {g.Edges[i].Target}");
			}
		}

		for (var i = 0; i < g.Edges.Count; i++)
		{
			for (var j = i + 1; j < g.Edges.Count; j++)
			{
				if (Overlap(segs[i], segs[j]))
				{
					overlaps++;
					report?.Add($"overlap: {Name(g, i)} runs on top of {Name(g, j)}");
				}

				if (Crosses(segs[i], segs[j]))
				{
					crossings++;
					report?.Add($"crossing: {Name(g, i)} crosses {Name(g, j)}");
				}

				var sharedSource = g.Edges[i].Source == g.Edges[j].Source;
				var sharedTarget = g.Edges[i].Target == g.Edges[j].Target;
				if ((sharedSource || sharedTarget) && CrossesNear(segs[i], segs[j], sharedSource))
				{
					early++;
					report?.Add($"early-crossing: {Name(g, i)} crosses {Name(g, j)} close to {(sharedSource ? g.Edges[i].Source : g.Edges[i].Target)}");
				}
			}
		}

		return new Result(overlaps, shortEnds, early, crossings);
	}

	private static string Name(PositionedGraph g, int i) => $"{g.Edges[i].Source}->{g.Edges[i].Target}";

	private static bool Overlap(List<Seg> a, List<Seg> b)
	{
		foreach (var p in a)
		{
			foreach (var q in b)
			{
				if (p.Horizontal && q.Horizontal && Math.Abs(p.Y0 - q.Y0) < 7)
				{
					if (Math.Min(Math.Max(p.X0, p.X1), Math.Max(q.X0, q.X1)) - Math.Max(Math.Min(p.X0, p.X1), Math.Min(q.X0, q.X1)) > 6)
						return true;
				}
				else if (p.Vertical && q.Vertical && Math.Abs(p.X0 - q.X0) < 7)
				{
					if (Math.Min(Math.Max(p.Y0, p.Y1), Math.Max(q.Y0, q.Y1)) - Math.Max(Math.Min(p.Y0, p.Y1), Math.Min(q.Y0, q.Y1)) > 6)
						return true;
				}
			}
		}

		return false;
	}

	// do the two lines cross anywhere
	private static bool Crosses(List<Seg> a, List<Seg> b)
	{
		foreach (var p in a)
		{
			foreach (var q in b)
			{
				if (p.Horizontal != q.Horizontal && Crosses(p, q, out _))
					return true;
			}
		}

		return false;
	}

	// Do the two lines cross within Near px, counted along each line from the shared box?
	private static bool CrossesNear(List<Seg> a, List<Seg> b, bool fromStart)
	{
		var sa = fromStart ? a : Reverse(a);
		var sb = fromStart ? b : Reverse(b);
		double da = 0;
		foreach (var p in sa)
		{
			double db = 0;
			foreach (var q in sb)
			{
				if (p.Horizontal != q.Horizontal && Crosses(p, q, out var at))
				{
					var along = DistanceTo(p, at) + da;
					var alongOther = DistanceTo(q, at) + db;
					if (along < Near && alongOther < Near)
						return true;
				}

				db += q.Length;
			}

			da += p.Length;
		}

		return false;
	}

	private static List<Seg> Reverse(List<Seg> s) => s.AsEnumerable().Reverse().Select(x => new Seg(x.X1, x.Y1, x.X0, x.Y0)).ToList();

	private static double DistanceTo(Seg s, (double X, double Y) at) => Math.Abs(at.X - s.X0) + Math.Abs(at.Y - s.Y0);

	private static bool Crosses(Seg h, Seg v, out (double X, double Y) at)
	{
		if (!h.Horizontal)
			(h, v) = (v, h);
		at = (v.X0, h.Y0);
		return v.X0 > Math.Min(h.X0, h.X1) + 0.5 && v.X0 < Math.Max(h.X0, h.X1) - 0.5 && h.Y0 > Math.Min(v.Y0, v.Y1) + 0.5 && h.Y0 < Math.Max(v.Y0, v.Y1) - 0.5;
	}
}
