using Mermaider.Models;

namespace Mermaider.Tests.Snapshots.LayoutSkeleton;

/// <summary>
/// Where edges meet the border of a box. A side with one port wants it in the middle; a side with n ports wants them evenly
/// spaced, border | gap | port | gap | port | gap | border, so the k-th of n sits at (k+1)/(n+1) of the side's length.
/// A port further than <see cref="Tolerance"/> px from its slot counts as a miss. Self-loops are ignored, and so is any port
/// that shares its exact spot with another on the same side (a shared trunk is one port).
/// </summary>
internal static class PortMetric
{
	internal const double Tolerance = 12;

	internal sealed record Result(int Ports, int Misses, double WorstDeviation)
	{
		internal static readonly Result None = new(0, 0, 0);
	}

	internal static Result Measure(PositionedGraph g) => Run(g, null);

	/// <summary>Every port that misses its slot, as a line of text: where it is, where it belongs and by how much it is off.</summary>
	internal static IReadOnlyList<string> Describe(PositionedGraph g)
	{
		var lines = new List<string>();
		Run(g, lines);
		return lines;
	}

	private static Result Run(PositionedGraph g, List<string>? report)
	{
		var nodes = g.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
		// (node, side) -> positions along the side; side 0 right, 1 bottom, 2 left, 3 top
		var sides = new Dictionary<(string, int), List<double>>();

		void Add(string id, int side, double at, Point where)
		{
			// an edge written against a subgraph ends on the subgraph's border: not a port of the node it names
			if (
				!nodes.TryGetValue(id, out var box) || where.X < box.X - 2 || where.X > box.X + box.Width + 2 || where.Y < box.Y -
					2 || where.Y > box.Y + box.Height + 2
			)
				return;
			if (!sides.TryGetValue((id, side), out var list))
				sides[(id, side)] = list = [];
			if (!list.Exists(x => Math.Abs(x - at) < 1))
				list.Add(at);
		}

		foreach (var e in g.Edges)
		{
			if (e.Points.Count < 2 || e.Source == e.Target)
				continue;
			// the side a run leaves or enters through follows from its direction
			Classify(e.Source, e.Points[0], e.Points[1]);
			Classify(e.Target, e.Points[^1], e.Points[^2]);
		}

		void Classify(string id, Point at, Point next)
		{
			double dx = next.X - at.X, dy = next.Y - at.Y;
			if (Math.Abs(dx) < 0.5 && Math.Abs(dy) < 0.5)
				return;
			if (Math.Abs(dy) >= Math.Abs(dx))
				Add(id, dy > 0 ? 1 : 3, at.X, at);
			else
				Add(id, dx > 0 ? 0 : 2, at.Y, at);
		}

		// how far each port sits from its slot
		var deviation = new Dictionary<(string, int, double), double>();
		foreach (var ((id, side), list) in sides)
		{
			if (!nodes.TryGetValue(id, out var n))
				continue;
			var along = side is 1 or 3;
			var start = along ? n.X : n.Y;
			var length = along ? n.Width : n.Height;
			list.Sort();
			for (var k = 0; k < list.Count; k++)
				deviation[(id, side, Math.Round(list[k]))] = Math.Abs(list[k] - (start + (length * (k + 1) / (list.Count + 1))));
		}

		// A straight line whose one end sits on its slot and the other does not: that port was moved on purpose, to make the line
		// straight instead of bending and coming back. It is not a miss.
		var straightened = new HashSet<(string, int, double)>();
		foreach (var e in g.Edges)
		{
			var pts = e.Points;
			if (pts.Count != 2 || e.Source == e.Target)
				continue;
			var down = Math.Abs(pts[1].Y - pts[0].Y) >= Math.Abs(pts[1].X - pts[0].X);

			(string, int, double) Key(string id, Point at, bool leaving, bool vertical, bool positive) =>
				vertical ? (id, leaving == positive ? 1 : 3, Math.Round(at.X)) : (id, leaving == positive ? 0 : 2, Math.Round(at.Y));

			var s0 = Key(e.Source, pts[0], true, down, down ? pts[1].Y > pts[0].Y : pts[1].X > pts[0].X);
			var t0 = Key(e.Target, pts[1], false, down, down ? pts[1].Y > pts[0].Y : pts[1].X > pts[0].X);
			var ds = deviation.TryGetValue(s0, out var a) ? a : 0;
			var dt = deviation.TryGetValue(t0, out var b) ? b : 0;
			if (ds <= Tolerance && dt > Tolerance)
				_ = straightened.Add(t0);
			else if (dt <= Tolerance && ds > Tolerance)
				_ = straightened.Add(s0);
		}

		int ports = 0, misses = 0;
		double worst = 0;
		foreach (var ((id, side), list) in sides)
		{
			if (!nodes.TryGetValue(id, out var n))
				continue;
			var along = side is 1 or 3;
			var start = along ? n.X : n.Y;
			var length = along ? n.Width : n.Height;
			list.Sort();
			for (var k = 0; k < list.Count; k++)
			{
				var ideal = start + (length * (k + 1) / (list.Count + 1));
				var dev = Math.Abs(list[k] - ideal);
				ports++;
				worst = Math.Max(worst, dev);
				if (dev > Tolerance && !straightened.Contains((id, side, Math.Round(list[k]))))
				{
					misses++;
					report?.Add(
						string.Create(
							System.Globalization.CultureInfo.InvariantCulture,
							$"{id} {(side switch { 0 => "right", 1 => "bottom", 2 => "left", _ => "top" })} port {k + 1} of {list.Count}: at {list[k]:0.#}, slot {ideal:0.#} (side {start:0.#}..{start + length:0.#}), off by {dev:0.#}"
						)
					);
				}
			}
		}

		return new Result(ports, misses, worst);
	}
}
