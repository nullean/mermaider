using System.Globalization;
using System.Text.RegularExpressions;
using Mermaider.Models;

namespace Mermaider.Tests.Snapshots.LayoutSkeleton;

/// <summary>
/// Turns, crossings and overlaps of the lines as drawn, measured the same way on our routes and on the edge paths of a
/// mermaid.js SVG, so the two can be compared directly.
/// </summary>
internal static partial class DrawnLines
{
	internal sealed record Result(int Lines, int Turns, int Crossings, int Overlaps);

	private readonly record struct Point(double X, double Y);

	[GeneratedRegex(@"<path\b[^>]*>", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
	private static partial Regex PathElement();

	[GeneratedRegex(@"\bclass=""[^""]*\b(flowchart-link|transition|relation|relationshipLine)\b", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
	private static partial Regex EdgeClass();

	[GeneratedRegex(@"\sd=""([^""]+)""", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
	private static partial Regex PathData();

	[GeneratedRegex(@"[A-Za-z]|-?\d*\.?\d+(?:e-?\d+)?", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
	private static partial Regex Token();

	internal static Result Ours(PositionedGraph g) => Measure(g.Edges.Select(e => Simplify(e.Points.Select(p => new Point(p.X, p.Y)))).ToList());

	internal static Result FromSvg(string svg) =>
		Measure(
			PathElement()
				.Matches(svg)
				.Select(m => m.Value)
				.Where(p => EdgeClass().IsMatch(p))
				.Select(p => Simplify(Parse(PathData().Match(p).Groups[1].Value)))
				.Where(l => l.Count >= 2)
				.ToList()
		);

	// M, L, H, V, Q, C and A, absolute coordinates: what mermaid.js writes for an edge
	private static IEnumerable<Point> Parse(string d)
	{
		var tokens = Token().Matches(d).Select(m => m.Value).ToList();
		var i = 0;
		var command = 'M';
		double x = 0, y = 0;

		double Next() => double.Parse(tokens[i++], CultureInfo.InvariantCulture);

		while (i < tokens.Count)
		{
			if (char.IsLetter(tokens[i][0]))
			{
				command = char.ToUpperInvariant(tokens[i++][0]);
				continue;
			}

			switch (command)
			{
				case 'H':
					x = Next();
					break;
				case 'V':
					y = Next();
					break;
				case 'Q':
					x = Next();
					y = Next();
					yield return new Point(x, y);
					x = Next();
					y = Next();
					break;
				case 'A':
					// the hop mermaid.js draws over a crossing: radii, rotation and flags, then where it ends
					i += 5;
					x = Next();
					y = Next();
					break;
				case 'C':
					i += 4;
					x = Next();
					y = Next();
					break;
				default:
					x = Next();
					y = Next();
					break;
			}

			yield return new Point(x, y);
		}
	}

	// drop repeated points and points in the middle of a straight run
	private static List<Point> Simplify(IEnumerable<Point> points)
	{
		var line = new List<Point>();
		foreach (var p in points)
		{
			if (line.Count > 0 && Math.Abs(line[^1].X - p.X) < 0.5 && Math.Abs(line[^1].Y - p.Y) < 0.5)
				continue;
			line.Add(p);
			while (line.Count >= 3 && Straight(line[^3], line[^2], line[^1]))
				line.RemoveAt(line.Count - 2);
		}

		return line;

		static bool Straight(Point a, Point b, Point c) =>
			(Math.Abs(a.X - b.X) < 0.5 && Math.Abs(b.X - c.X) < 0.5) || (Math.Abs(a.Y - b.Y) < 0.5 && Math.Abs(b.Y - c.Y) < 0.5);
	}

	private static Result Measure(List<List<Point>> lines)
	{
		int crossings = 0, overlaps = 0;
		for (var i = 0; i < lines.Count; i++)
		{
			for (var j = i + 1; j < lines.Count; j++)
			{
				var (crosses, overlap) = Compare(lines[i], lines[j]);
				if (crosses)
					crossings++;
				if (overlap)
					overlaps++;
			}
		}

		return new Result(lines.Count, lines.Sum(l => Math.Max(0, l.Count - 2)), crossings, overlaps);
	}

	private static (bool Crosses, bool Overlaps) Compare(List<Point> a, List<Point> b)
	{
		bool crosses = false, overlaps = false;
		for (var i = 0; i + 1 < a.Count; i++)
		{
			for (var j = 0; j + 1 < b.Count; j++)
			{
				Point p = a[i], q = a[i + 1], r = b[j], s = b[j + 1];
				var h1 = Math.Abs(p.Y - q.Y) < 0.5;
				var h2 = Math.Abs(r.Y - s.Y) < 0.5;
				if (h1 != h2)
				{
					var (h0, h3, v0, v1) = h1 ? (p, q, r, s) : (r, s, p, q);
					crosses |= v0.X > Math.Min(h0.X, h3.X) + 0.5 && v0.X < Math.Max(h0.X, h3.X) - 0.5 && h0.Y > Math.Min(v0.Y, v1.Y) + 0.5 && h0.Y < Math.Max(
						v0.Y,
						v1.Y
					) - 0.5;
				}
				else if (h1)
					overlaps |= Math.Abs(p.Y - r.Y) < 7 && Shared(p.X, q.X, r.X, s.X) > 6;
				else if (Math.Abs(p.X - q.X) < 0.5 && Math.Abs(r.X - s.X) < 0.5)
					overlaps |= Math.Abs(p.X - r.X) < 7 && Shared(p.Y, q.Y, r.Y, s.Y) > 6;
			}
		}

		return (crosses, overlaps);

		static double Shared(double a0, double a1, double b0, double b1) =>
			Math.Min(Math.Max(a0, a1), Math.Max(b0, b1)) - Math.Max(Math.Min(a0, a1), Math.Min(b0, b1));
	}
}
