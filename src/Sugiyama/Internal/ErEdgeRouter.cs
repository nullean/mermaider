namespace Sugiyama.Internal;

/// <summary>
/// Orthogonal routes for port-aware (ER) layouts: exit port → short jog next to the source → column
/// (the per-edge gap dummy computed by BK, which is where the label sits) → short jog next to the
/// target → entry port. Long edges run straight through their virtual-node column in between.
/// </summary>
internal static class ErEdgeRouter
{
	// The straight run next to a node must contain the whole cardinality marker (up to ~27px) plus a corner.
	internal const double Stub = 28;
	private const double SnapTolerance = 14;

	internal static List<EdgeRouter.RoutedEdge> Run(GraphBuffer graph, IReadOnlyList<LayoutEdge> inputEdges, bool useSideRouting, ISet<string>? shaped = null)
	{
		var edges = graph.Edges;
		var next = new Dictionary<(int From, int Orig), int>();
		var starts = new List<int>();
		for (var ei = 0; ei < edges.Count; ei++)
		{
			var e = edges[ei];
			if (e.From >= graph.RealNodeCount)
				next[(e.From, e.OriginalIndex)] = ei;
			else
				starts.Add(ei);
		}

		var results = new List<EdgeRouter.RoutedEdge>(starts.Count);
		var chains = new List<List<int>>(starts.Count);
		foreach (var first in starts)
		{
			var chain = new List<int> { first };
			var cur = edges[first].To;
			while (cur >= graph.RealNodeCount && next.TryGetValue((cur, edges[first].OriginalIndex), out var ne))
			{
				chain.Add(ne);
				cur = edges[ne].To;
			}

			var points = Route(graph, chain, out var labelPos);
			if (edges[first].Reversed)
				points.Reverse();
			results.Add(new EdgeRouter.RoutedEdge(edges[first].OriginalIndex, edges[first].Reversed, points, labelPos));
			chains.Add(chain);
		}

		ReduceCrossingsByVariants(graph, results, chains, inputEdges, useSideRouting);
		SlotHorizontalRuns(graph, results);
		RemoveTinyJogs(results);
		StraightenLongRuns(graph, results, inputEdges, useSideRouting, shaped);
		return results;
	}

	/// <summary>
	/// For short (single-gap) edges that cross another edge, try moving the single horizontal run to the top or bottom of the gap
	/// (vertical at the exit or entry port instead of a separate label column). Keep a variant only if it strictly reduces that edge's
	/// crossings (or, at equal crossings, its bends) and its label stays clear of every other edge and label.
	/// </summary>
	private static void ReduceCrossingsByVariants(
		GraphBuffer g,
		List<EdgeRouter.RoutedEdge> routes,
		List<List<int>> chains,
		IReadOnlyList<LayoutEdge> input,
		bool horizontalFlow
	)
	{
		bool Shares(int a, int b)
		{
			var ea = input[routes[a].OriginalIndex];
			var eb = input[routes[b].OriginalIndex];
			return ea.Source == eb.Source || ea.Target == eb.Target || ea.Source == eb.Target || ea.Target == eb.Source;
		}

		int CrossingsOf(int idx, List<LayoutPoint> pts)
		{
			var n = 0;
			for (var o = 0; o < routes.Count; o++)
			{
				if (o != idx && !Shares(idx, o) && PathsCross(pts, routes[o].Points))
					n++;
			}
			return n;
		}

		(double W, double H) LabelSize(int idx)
		{
			var e = input[routes[idx].OriginalIndex];
			return horizontalFlow ? (e.LabelHeight, e.LabelWidth) : (e.LabelWidth, e.LabelHeight);
		}

		bool LabelClear(int idx, LayoutPoint at)
		{
			var (w, h) = LabelSize(idx);
			double x0 = at.X - (w / 2), x1 = at.X + (w / 2), y0 = at.Y - (h / 2), y1 = at.Y + (h / 2);
			for (var o = 0; o < routes.Count; o++)
			{
				if (o == idx)
					continue;
				if (routes[o].LabelPosition is { } lp)
				{
					var (ow, oh) = LabelSize(o);
					if (x1 + 4 > lp.X - (ow / 2) && x0 - 4 < lp.X + (ow / 2) && y1 + 4 > lp.Y - (oh / 2) && y0 - 4 < lp.Y + (oh / 2))
						return false;
				}
				var pts = routes[o].Points;
				for (var k = 0; k < pts.Count - 1; k++)
				{
					double sx0 = Math.Min(pts[k].X, pts[k + 1].X), sx1 = Math.Max(pts[k].X, pts[k + 1].X);
					double sy0 = Math.Min(pts[k].Y, pts[k + 1].Y), sy1 = Math.Max(pts[k].Y, pts[k + 1].Y);
					if (sx1 > x0 + 1 && sx0 < x1 - 1 && sy1 > y0 + 1 && sy0 < y1 - 1)
						return false;
				}
			}
			return true;
		}

		for (var pass = 0; pass < 3; pass++)
		{
			var improved = false;
			for (var i = 0; i < routes.Count; i++)
			{
				if (chains[i].Count != 1 || routes[i].OriginalIndex >= input.Count)
					continue;
				var current = CrossingsOf(i, routes[i].Points);
				var bracket = IsBracket(routes[i].Points);
				var bends = routes[i].Points.Count - 2;
				// a single-gap edge needs two bends at most: more means a jog next to a node that a variant can remove
				if (current == 0 && !bracket && bends <= 2)
					continue;

				for (var variant = 1; variant <= 2; variant++)
				{
					var pts = Route(g, chains[i], out var label, variant);
					if (routes[i].Reversed)
						pts.Reverse();
					var hasLabel = input[routes[i].OriginalIndex].LabelWidth > 0;
					var after = CrossingsOf(i, pts);
					var simpler = pts.Count - 2 < bends;
					if (after > current || (after == current && !bracket && !simpler) || (hasLabel && (label is null || !LabelClear(i, label.Value))))
						continue;
					routes[i].ReplacePoints(pts);
					if (hasLabel)
						routes[i].SetLabelPosition(label!.Value);
					improved = true;
					break;
				}
			}

			if (!improved)
				break;
		}
	}

	/// <summary>
	/// A long edge rides the virtual column of each layer it crosses, then jogs sideways to its ports. When its vertical run can
	/// sit on the port's own x (clear of entities, other edges and labels, without adding a crossing) the two jogs go away.
	/// </summary>
	private static void StraightenLongRuns(
		GraphBuffer g,
		List<EdgeRouter.RoutedEdge> routes,
		IReadOnlyList<LayoutEdge> input,
		bool horizontalFlow,
		ISet<string>? shaped
	)
	{
		const double clear = 7;

		bool Shares(int a, int b)
		{
			var ea = input[routes[a].OriginalIndex];
			var eb = input[routes[b].OriginalIndex];
			return ea.Source == eb.Source || ea.Target == eb.Target || ea.Source == eb.Target || ea.Target == eb.Source;
		}

		bool HitsNode(List<LayoutPoint> pts)
		{
			for (var n = 0; n < g.RealNodeCount; n++)
			{
				double x0 = g.X[n] - 4, x1 = g.X[n] + g.NodeWidths[n] + 4, y0 = g.Y[n] - 4, y1 = g.Y[n] + g.NodeHeights[n] + 4;
				if (pts[0].X >= x0 && pts[0].X <= x1 && pts[0].Y >= y0 && pts[0].Y <= y1)
					continue;
				if (pts[^1].X >= x0 && pts[^1].X <= x1 && pts[^1].Y >= y0 && pts[^1].Y <= y1)
					continue;
				for (var k = 0; k + 1 < pts.Count; k++)
				{
					double sx0 = Math.Min(pts[k].X, pts[k + 1].X), sx1 = Math.Max(pts[k].X, pts[k + 1].X);
					double sy0 = Math.Min(pts[k].Y, pts[k + 1].Y), sy1 = Math.Max(pts[k].Y, pts[k + 1].Y);
					if (sx1 > x0 && sx0 < x1 && sy1 > y0 && sy0 < y1)
						return true;
				}
			}

			return false;
		}

		// parallel runs of two routes that sit closer than `clear` and overlap read as one line
		bool Merges(List<LayoutPoint> a, List<LayoutPoint> b, bool interiorOnly)
		{
			for (var i = 0; i + 1 < a.Count; i++)
			{
				for (var j = 0; j + 1 < b.Count; j++)
				{
					if (interiorOnly && (i == 0 || j == 0 || i + 2 >= a.Count || j + 2 >= b.Count))
						continue;
					bool av = Math.Abs(a[i].X - a[i + 1].X) < 0.01, bv = Math.Abs(b[j].X - b[j + 1].X) < 0.01;
					if (av != bv)
						continue;
					var (ac, a0, a1) = av
						? (a[i].X, Math.Min(a[i].Y, a[i + 1].Y), Math.Max(a[i].Y, a[i + 1].Y))
						: (a[i].Y, Math.Min(a[i].X, a[i + 1].X), Math.Max(a[i].X, a[i + 1].X));
					var (bc, b0, b1) = bv
						? (b[j].X, Math.Min(b[j].Y, b[j + 1].Y), Math.Max(b[j].Y, b[j + 1].Y))
						: (b[j].Y, Math.Min(b[j].X, b[j + 1].X), Math.Max(b[j].X, b[j + 1].X));
					if (Math.Abs(ac - bc) < clear && Math.Min(a1, b1) - Math.Max(a0, b0) > 6)
						return true;
				}
			}

			return false;
		}

		(double W, double H) LabelSize(int idx)
		{
			var e = input[routes[idx].OriginalIndex];
			return horizontalFlow ? (e.LabelHeight, e.LabelWidth) : (e.LabelWidth, e.LabelHeight);
		}

		// the moved route may not run through another edge's label
		bool HitsLabel(int other, List<LayoutPoint> pts)
		{
			if (routes[other].LabelPosition is not { } lp)
				return false;
			var (w, h) = LabelSize(other);
			double x0 = lp.X - (w / 2) - 2, x1 = lp.X + (w / 2) + 2, y0 = lp.Y - (h / 2) - 2, y1 = lp.Y + (h / 2) + 2;
			for (var k = 0; k + 1 < pts.Count; k++)
			{
				if (
					Math.Max(pts[k].X, pts[k + 1].X) > x0 && Math.Min(pts[k].X, pts[k + 1].X) < x1 && Math.Max(pts[k].Y, pts[k + 1].Y) > y0 && Math.Min(
						pts[k].Y,
						pts[k + 1].Y
					) < y1
				)
					return true;
			}

			return false;
		}

		bool LabelClearOf(int idx, List<LayoutPoint> own, LayoutPoint at) => LabelClear(idx, at) && OnPath(own, at);

		bool LabelClear(int idx, LayoutPoint at)
		{
			var (w, h) = LabelSize(idx);
			double x0 = at.X - (w / 2) - 2, x1 = at.X + (w / 2) + 2, y0 = at.Y - (h / 2) - 2, y1 = at.Y + (h / 2) + 2;
			for (var n = 0; n < g.RealNodeCount; n++)
			{
				if (x1 > g.X[n] && x0 < g.X[n] + g.NodeWidths[n] && y1 > g.Y[n] && y0 < g.Y[n] + g.NodeHeights[n])
					return false;
			}

			for (var o = 0; o < routes.Count; o++)
			{
				if (o == idx)
					continue;
				if (routes[o].LabelPosition is { } lp)
				{
					var (ow, oh) = LabelSize(o);
					if (x1 + 4 > lp.X - (ow / 2) && x0 - 4 < lp.X + (ow / 2) && y1 + 4 > lp.Y - (oh / 2) && y0 - 4 < lp.Y + (oh / 2))
						return false;
				}

				var pts = routes[o].Points;
				for (var k = 0; k + 1 < pts.Count; k++)
				{
					if (
						Math.Max(pts[k].X, pts[k + 1].X) > x0 && Math.Min(pts[k].X, pts[k + 1].X) < x1 && Math.Max(pts[k].Y, pts[k + 1].Y) > y0 && Math.Min(
							pts[k].Y,
							pts[k + 1].Y
						) < y1
					)
						return false;
				}
			}

			return true;
		}

		const double MaxShift = 48; // a straight line beats a centred port: a port leaves its slot this far to make one
		const double MaxAlign = 60;
		const double PortGap = 40;
		const double CornerInset = 10;

		// The node whose border the point sits on, and the x range its ports may use.
		int NodeAt(LayoutPoint pt)
		{
			for (var n = 0; n < g.RealNodeCount; n++)
			{
				if (pt.X >= g.X[n] - 1 && pt.X <= g.X[n] + g.NodeWidths[n] + 1 && pt.Y >= g.Y[n] - 1 && pt.Y <= g.Y[n] + g.NodeHeights[n] + 1)
					return n;
			}

			return -1;
		}

		// A Z with two short stubs and a few px of jog straightens by sliding both ports to one x, when each stays clear of the
		// entity's corners and of the other ports on its side.
		bool TryAlignPorts(int ri)
		{
			var r = routes[ri];
			var pts = r.Points;
			if (Math.Abs(pts[0].Y - pts[1].Y) < 0.01 || Math.Abs(pts[1].Y - pts[2].Y) > 0.01 || Math.Abs(pts[2].Y - pts[3].Y) < 0.01)
				return false;
			int a = NodeAt(pts[0]), b = NodeAt(pts[3]);
			// ports slide along a straight side: a diamond or circle has none
			if (a < 0 || b < 0 || a == b || (shaped is not null && (shaped.Contains(g.NodeIds[a]) || shaped.Contains(g.NodeIds[b]))))
				return false;

			bool Fits(int node, LayoutPoint port, double x)
			{
				// a port that stays where it is needs no room it does not already have
				if (Math.Abs(port.X - x) < 0.5)
					return true;
				if (x < g.X[node] + CornerInset || x > g.X[node] + g.NodeWidths[node] - CornerInset)
					return false;
				for (var o = 0; o < routes.Count; o++)
				{
					if (o == ri)
						continue;
					foreach (var q in new[] { routes[o].Points[0], routes[o].Points[^1] })
					{
						if (Math.Abs(q.Y - port.Y) < 1 && Math.Abs(q.X - x) < PortGap && NodeAt(q) == node)
							return false;
					}
				}

				return true;
			}

			var candidates = new[] { pts[3].X, pts[0].X, (pts[0].X + pts[3].X) / 2 };
			foreach (var xt in candidates)
			{
				if (Math.Abs(xt - pts[0].X) > MaxShift || Math.Abs(xt - pts[3].X) > MaxShift || !Fits(a, pts[0], xt) || !Fits(b, pts[3], xt))
					continue;
				List<LayoutPoint> moved = [new(xt, pts[0].Y), new(xt, pts[3].Y)];
				if (HitsNode(moved) || Crossings(ri, moved) > Crossings(ri, pts))
					continue;
				var merges = false;
				for (var o = 0; o < routes.Count && !merges; o++)
					merges = o != ri && (Merges(moved, routes[o].Points, Shares(ri, o)) || HitsLabel(o, moved));
				if (merges)
					continue;
				LayoutPoint? newLabel = null;
				if (r.LabelPosition is { } lp)
				{
					var kept = new LayoutPoint(xt, lp.Y);
					newLabel = LabelClear(ri, kept) ? kept : LabelSpot(ri, moved);
					if (newLabel is null)
						continue;
				}

				r.ReplacePoints(moved);
				if (newLabel is { } set)
					r.SetLabelPosition(set);
				return true;
			}

			return false;
		}

		for (var pass = 0; pass < 4; pass++)
		{
			var changed = false;
			for (var ri = 0; ri < routes.Count; ri++)
			{
				var r = routes[ri];
				if (r.OriginalIndex >= input.Count)
					continue;
				var pts = r.Points;
				if (pts.Count == 4 && Math.Abs(pts[0].X - pts[3].X) is > 0.5 and <= MaxAlign && TryAlignPorts(ri))
				{
					changed = true;
					continue;
				}

				if (pts.Count < 6)
					continue;
				var crossBefore = Crossings(ri, pts);
				var done = false;
				for (var i = 1; i + 2 < pts.Count && !done; i++)
				{
					if (Math.Abs(pts[i].X - pts[i + 1].X) > 0.01 || Math.Abs(pts[i].Y - pts[i + 1].Y) < 1)
						continue;
					// onto an end's column, or onto the run before or after: the last two flatten a zigzag in the middle of a long line
					foreach (var xt in new[] { pts[^1].X, pts[0].X, pts[i - 1].X, pts[i + 2].X })
					{
						if (Math.Abs(xt - pts[i].X) < 0.5)
							continue;
						List<LayoutPoint> moved = [.. pts];
						moved[i] = new LayoutPoint(xt, pts[i].Y);
						moved[i + 1] = new LayoutPoint(xt, pts[i + 1].Y);
						moved = Simplify(moved);
						if (moved.Count >= pts.Count || HitsNode(moved) || Crossings(ri, moved) > crossBefore)
							continue;
						var merges = false;
						for (var o = 0; o < routes.Count && !merges; o++)
							merges = o != ri && (Merges(moved, routes[o].Points, Shares(ri, o)) || HitsLabel(o, moved));
						if (merges)
							continue;
						var label = r.LabelPosition;
						var oldX = pts[i].X;
						var labelMoves = label is { } lp && Math.Abs(lp.X - oldX) < 0.5 && lp.Y >= Math.Min(pts[i].Y, pts[i + 1].Y) - 1 && lp.Y <= Math.Max(
							pts[i].Y,
							pts[i + 1].Y
						) + 1;
						LayoutPoint? at = null;
						if (label is { } old)
						{
							// the label follows its run, or stays where it is, when that spot is clear and on the line; else another spot on the line
							var kept = labelMoves ? new LayoutPoint(xt, old.Y) : old;
							at = OnPath(moved, kept) && (!labelMoves || LabelClear(ri, kept)) ? kept : LabelSpot(ri, moved);
							if (at is null)
								continue;
						}

						r.ReplacePoints(moved);
						if (at is { } spot)
							r.SetLabelPosition(spot);
						done = changed = true;
						break;
					}
				}
			}

			if (!changed)
				break;
		}

		static bool OnPath(List<LayoutPoint> pts, LayoutPoint at)
		{
			for (var k = 0; k + 1 < pts.Count; k++)
			{
				if (
					at.X >= Math.Min(pts[k].X, pts[k + 1].X) - 1 && at.X <= Math.Max(pts[k].X, pts[k + 1].X) + 1 && at.Y >= Math.Min(pts[k].Y, pts[k + 1].Y) -
						1 && at.Y <= Math.Max(pts[k].Y, pts[k + 1].Y) + 1
				)
					return true;
			}

			return false;
		}

		// a label near one end of a very long upright run goes back to its middle
		for (var ri = 0; ri < routes.Count; ri++)
		{
			if (routes[ri].LabelPosition is not { } label)
				continue;
			var (top, length) = LongestUpright(routes[ri].Points);
			if (length < 160 || (Math.Abs(label.X - top.X) < 1 && Math.Abs(label.Y - (top.Y + (length / 2))) < length / 4))
				continue;
			if (LabelSpot(ri, routes[ri].Points) is { } spot)
				routes[ri].SetLabelPosition(spot);
		}

		static (LayoutPoint Top, double Length) LongestUpright(List<LayoutPoint> pts)
		{
			(LayoutPoint Top, double Length) best = (default, 0);
			for (var k = 0; k + 1 < pts.Count; k++)
			{
				var length = Math.Abs(pts[k + 1].Y - pts[k].Y);
				if (Math.Abs(pts[k].X - pts[k + 1].X) < 0.01 && length > best.Length)
					best = (pts[k].Y < pts[k + 1].Y ? pts[k] : pts[k + 1], length);
			}

			return best;
		}

		// the clearest place for a label near the middle of the longest upright run
		LayoutPoint? LabelSpot(int idx, List<LayoutPoint> pts)
		{
			var (top, length) = LongestUpright(pts);
			if (length < LabelSize(idx).H + 16)
				return null;
			foreach (var f in new[] { 0.5, 0.4, 0.6, 0.3, 0.7 })
			{
				var at = new LayoutPoint(top.X, top.Y + (length * f));
				if (LabelClearOf(idx, pts, at))
					return at;
			}

			return null;
		}

		int Crossings(int idx, List<LayoutPoint> pts)
		{
			var n = 0;
			for (var o = 0; o < routes.Count; o++)
			{
				if (o != idx && !Shares(idx, o) && PathsCross(pts, routes[o].Points))
					n++;
			}

			return n;
		}
	}

	/// <summary>Number of edge pairs (sharing no endpoint) whose routes cross.</summary>
	internal static int CountCrossings(List<EdgeRouter.RoutedEdge> routes, IReadOnlyList<LayoutEdge> inputEdges)
	{
		var crossings = 0;
		for (var a = 0; a < routes.Count; a++)
		{
			for (var b = a + 1; b < routes.Count; b++)
			{
				if (routes[a].OriginalIndex >= inputEdges.Count || routes[b].OriginalIndex >= inputEdges.Count)
					continue;
				var ea = inputEdges[routes[a].OriginalIndex];
				var eb = inputEdges[routes[b].OriginalIndex];
				if (ea.Source == eb.Source || ea.Target == eb.Target || ea.Source == eb.Target || ea.Target == eb.Source)
					continue;
				if (PathsCross(routes[a].Points, routes[b].Points))
					crossings++;
			}
		}
		return crossings;
	}

	/// <summary>A route whose label column sits outside both ports (a '[' or ']' shape): two jogs in opposite directions.</summary>
	private static bool IsBracket(List<LayoutPoint> pts)
	{
		if (pts.Count != 6)
			return false;
		var first = pts[2].X - pts[1].X;
		var last = pts[4].X - pts[3].X;
		return first * last < 0 && Math.Abs(first) > 8 && Math.Abs(last) > 8;
	}

	private static bool PathsCross(List<LayoutPoint> a, List<LayoutPoint> b)
	{
		for (var i = 0; i < a.Count - 1; i++)
		{
			for (var j = 0; j < b.Count - 1; j++)
			{
				if (SegmentsCross(a[i], a[i + 1], b[j], b[j + 1]))
					return true;
			}
		}
		return false;
	}

	private static bool SegmentsCross(LayoutPoint p, LayoutPoint q, LayoutPoint r, LayoutPoint s)
	{
		var d1x = q.X - p.X;
		var d1y = q.Y - p.Y;
		var d2x = s.X - r.X;
		var d2y = s.Y - r.Y;
		var den = (d1x * d2y) - (d1y * d2x);
		if (Math.Abs(den) < 1e-9)
			return false;
		var t = (((r.X - p.X) * d2y) - ((r.Y - p.Y) * d2x)) / den;
		var u = (((r.X - p.X) * d1y) - ((r.Y - p.Y) * d1x)) / den;
		return t is > 1e-3 and < 1 - 1e-3 && u is > 1e-3 and < 1 - 1e-3;
	}

	/// <summary>
	/// A sideways jog of only a few px reads as a bump or kink. Remove it by sliding the neighbouring vertical run (never one that
	/// holds a port) onto the other side of the jog.
	/// </summary>
	private static void RemoveTinyJogs(List<EdgeRouter.RoutedEdge> routes)
	{
		const double minJog = 12;
		foreach (var r in routes)
		{
			var pts = r.Points;
			for (var pass = 0; pass < 3; pass++)
			{
				var changed = false;
				for (var i = 1; i + 2 < pts.Count; i++)
				{
					if (Math.Abs(pts[i].Y - pts[i + 1].Y) > 0.01)
						continue;
					var dx = pts[i + 1].X - pts[i].X;
					if (Math.Abs(dx) is < 0.5 or >= minJog)
						continue;

					if (i + 2 < pts.Count - 1 && Math.Abs(pts[i + 1].X - pts[i + 2].X) < 0.01)
					{
						pts[i + 1] = new LayoutPoint(pts[i].X, pts[i + 1].Y);
						pts[i + 2] = new LayoutPoint(pts[i].X, pts[i + 2].Y);
						changed = true;
					}
					else if (i - 1 > 0 && Math.Abs(pts[i - 1].X - pts[i].X) < 0.01)
					{
						pts[i] = new LayoutPoint(pts[i + 1].X, pts[i].Y);
						pts[i - 1] = new LayoutPoint(pts[i + 1].X, pts[i - 1].Y);
						changed = true;
					}
				}
				if (!changed)
					break;
			}

			var simplified = Simplify(pts);
			pts.Clear();
			pts.AddRange(simplified);
		}
	}

	private sealed class HRun
	{
		internal List<LayoutPoint> Pts = [];
		internal int I;
		internal double Y;
		internal double Xl;
		internal double Xr;
		internal double XUp = double.NaN;
		internal double XDown = double.NaN;
		internal int Gap;
	}

	/// <summary>
	/// Horizontal runs of different edges that overlap in x and sit at (nearly) the same y would merge into one
	/// line. Give each run in such a cluster its own y slot, ordered so no run's vertical stub/column crosses
	/// another run of the cluster when that can be avoided.
	/// </summary>
	private static void SlotHorizontalRuns(GraphBuffer g, List<EdgeRouter.RoutedEdge> routes)
	{
		const double slotStep = 12;
		const double clusterDy = 12;

		var layerTop = new double[g.LayerCount];
		var layerBottom = new double[g.LayerCount];
		for (var li = 0; li < g.LayerCount; li++)
		{
			layerTop[li] = double.MaxValue;
			layerBottom[li] = double.MinValue;
			foreach (var v in g.LayerNodes[li])
			{
				layerTop[li] = Math.Min(layerTop[li], g.Y[v]);
				layerBottom[li] = Math.Max(layerBottom[li], v < g.RealNodeCount ? g.Y[v] + g.NodeHeights[v] : g.Y[v]);
			}
		}

		const int bandBase = 100000;
		var minHeight = new double[g.LayerCount];
		for (var li = 0; li < g.LayerCount; li++)
		{
			minHeight[li] = double.MaxValue;
			foreach (var v in g.LayerNodes[li])
			{
				if (v < g.RealNodeCount)
					minHeight[li] = Math.Min(minHeight[li], g.NodeHeights[v]);
			}
			if (minHeight[li] == double.MaxValue)
				minHeight[li] = 30;
		}

		int GapOf(double y)
		{
			for (var li = 0; li < g.LayerCount - 1; li++)
			{
				if (y >= layerBottom[li] - 0.5 && y <= layerTop[li + 1] + 0.5)
					return y >= layerTop[li + 1] - 0.5 ? bandBase + li + 1 : li;
			}

			// A long edge's jog between virtual columns sits a few px below its layer's top: slot it inside that band.
			for (var li = 0; li < g.LayerCount; li++)
			{
				if (y > layerTop[li] + 0.5 && y < layerTop[li] + 16)
					return bandBase + li;
			}
			return -1;
		}

		var runs = new List<HRun>();
		foreach (var r in routes)
		{
			var pts = r.Points;
			for (var i = 1; i + 2 < pts.Count; i++)
			{
				if (Math.Abs(pts[i].Y - pts[i + 1].Y) > 0.01 || Math.Abs(pts[i].X - pts[i + 1].X) < 2)
					continue;
				var y = pts[i].Y;
				var gap = GapOf(y);
				if (gap < 0)
					continue;
				var run = new HRun { Pts = pts, I = i, Y = y, Xl = Math.Min(pts[i].X, pts[i + 1].X), Xr = Math.Max(pts[i].X, pts[i + 1].X), Gap = gap, };
				if (pts[i - 1].Y < y)
					run.XUp = pts[i].X;
				else
					run.XDown = pts[i].X;
				if (pts[i + 2].Y < y)
					run.XUp = pts[i + 1].X;
				else
					run.XDown = pts[i + 1].X;
				runs.Add(run);
			}
		}

		var parent = Enumerable.Range(0, runs.Count).ToArray();

		int Find(int x) => parent[x] == x ? x : parent[x] = Find(parent[x]);

		for (var a = 0; a < runs.Count; a++)
		{
			for (var b = a + 1; b < runs.Count; b++)
			{
				if (runs[a].Gap != runs[b].Gap || ReferenceEquals(runs[a].Pts, runs[b].Pts))
					continue;
				if (Math.Abs(runs[a].Y - runs[b].Y) > clusterDy)
					continue;
				if (Math.Min(runs[a].Xr, runs[b].Xr) - Math.Max(runs[a].Xl, runs[b].Xl) < 2)
					continue;
				parent[Find(a)] = Find(b);
			}
		}

		foreach (var group in runs.Select((r, idx) => (r, idx)).GroupBy(t => Find(t.idx)))
		{
			var members = group.Select(t => t.r).ToList();
			if (members.Count < 2)
				continue;

			var n = members.Count;
			var before = new List<int>[n];
			var indeg = new int[n];
			for (var i = 0; i < n; i++)
				before[i] = [];

			// a above b (a.Y < b.Y) avoids: a's up-vertical crossing b (needs b below a) and a's down-vertical crossing b (needs b above a).
			for (var a = 0; a < n; a++)
			{
				for (var b = 0; b < n; b++)
				{
					if (a == b || Math.Min(members[a].Xr, members[b].Xr) - Math.Max(members[a].Xl, members[b].Xl) < 2)
						continue;
					var up = members[a].XUp;
					var down = members[a].XDown;
					if (!double.IsNaN(up) && up > members[b].Xl && up < members[b].Xr)
					{
						before[a].Add(b); // a above b
						indeg[b]++;
					}
					if (!double.IsNaN(down) && down > members[b].Xl && down < members[b].Xr)
					{
						before[b].Add(a); // b above a
						indeg[a]++;
					}
				}
			}

			var rank = new int[n];
			var placed = new bool[n];
			for (var k = 0; k < n; k++)
			{
				var pick = -1;
				for (var i = 0; i < n && pick < 0; i++)
				{
					if (!placed[i] && indeg[i] == 0)
						pick = i;
				}
				if (pick < 0)
				{
					for (var i = 0; i < n; i++)
					{
						if (!placed[i] && (pick < 0 || indeg[i] < indeg[pick]))
							pick = i;
					}
				}
				placed[pick] = true;
				rank[pick] = k;
				foreach (var t in before[pick])
					indeg[t]--;
			}

			var gap = members[0].Gap;
			double lo;
			double hi;
			if (gap >= bandBase)
			{
				var band = gap - bandBase;
				lo = layerTop[band] + 3;
				hi = layerTop[band] + Math.Max(12, Math.Min(34, minHeight[band] - 3));
			}
			else
			{
				lo = layerBottom[gap] + 4;
				hi = layerTop[gap + 1] - 4;
				// the lanes keep a straight 20px off both entities when the gap has room for all of them at the calm step
				if (hi - lo - 32 >= slotStep * (n - 1))
				{
					lo += 16;
					hi -= 16;
				}
			}

			var baseY = members.Average(m => m.Y);
			var step = Math.Min(slotStep, Math.Max(2, (hi - lo) / (n + 1)));
			var first = baseY - (step * (n - 1) / 2);
			first = Math.Max(lo, Math.Min(first, hi - (step * (n - 1))));
			for (var i = 0; i < n; i++)
			{
				var y = first + (rank[i] * step);
				var m = members[i];
				m.Pts[m.I] = new LayoutPoint(m.Pts[m.I].X, y);
				m.Pts[m.I + 1] = new LayoutPoint(m.Pts[m.I + 1].X, y);
			}
		}
	}

	// A virtual node has no body: its "bottom" is the bottom of the row it passes through, so jogs happen in the gap below
	// the row instead of inside it (where they would run under the row's entities).
	private static double BottomOf(GraphBuffer g, int node)
	{
		if (node < g.RealNodeCount)
			return g.Y[node] + g.NodeHeights[node];
		var bottom = g.Y[node];
		foreach (var v in g.LayerNodes[g.Layers[node]])
		{
			if (v < g.RealNodeCount)
				bottom = Math.Max(bottom, g.Y[v] + g.NodeHeights[v]);
		}
		return bottom;
	}

	private static double CentreX(GraphBuffer g, int node) => g.X[node] + (node < g.RealNodeCount ? g.NodeWidths[node] / 2.0 : 0);

	private static List<LayoutPoint> Route(GraphBuffer g, List<int> chain, out LayoutPoint? labelPos, int variant = 0)
	{
		var edges = g.Edges;
		var src = edges[chain[0]].From;
		var tgt = edges[chain[^1]].To;
		labelPos = null;

		var srcPortX = g.X[src] + (g.PortOutOff.Length > chain[0] && g.PortOutOff[chain[0]] > 0 ? g.PortOutOff[chain[0]] : g.NodeWidths[src] / 2.0);
		var entryX = g.X[tgt] + (g.PortInOff.Length > chain[^1] && g.PortInOff[chain[^1]] > 0 ? g.PortInOff[chain[^1]] : g.NodeWidths[tgt] / 2.0);
		var srcBottom = BottomOf(g, src);
		var tgtTop = g.Y[tgt];

		var requests = new List<(double X, double Y)>();
		for (var i = 0; i < chain.Count; i++)
		{
			var e = edges[chain[i]];
			var a = e.From;
			var b = e.To;
			var bottomA = BottomOf(g, a);
			var topB = g.Y[b];
			var col = g.ColumnX.Length > chain[i] ? g.ColumnX[chain[i]] : double.NaN;
			var nextX = i == chain.Count - 1 ? entryX : CentreX(g, b);

			// Variants for single-gap edges: 1 = vertical at the exit port (one run at the bottom), 2 = vertical at the entry port (one run at the top).
			if (variant != 0 && chain.Count == 1)
				col = variant == 1 ? srcPortX : entryX;

			// A jog of a few px reads as a slanted line once corners are rounded: run straight instead.
			if (!double.IsNaN(col))
			{
				if (i == 0 && Math.Abs(col - srcPortX) < SnapTolerance)
					col = srcPortX;
				else if (i == chain.Count - 1 && Math.Abs(col - nextX) < SnapTolerance)
					col = nextX;
			}

			var toVirtual = i < chain.Count - 1;
			if (!double.IsNaN(col))
			{
				var yTop = bottomA + Stub;
				var yBot = topB - Stub;
				if (yTop > yBot)
					yTop = yBot = (bottomA + topB) / 2;
				if (toVirtual)
				{
					// Long edge: jog straight to the virtual-node column right below the source (like ELK), not along the next
					// layer's tops, so the line never looks attached to a node it merely passes. The label rides that column.
					requests.Add((nextX, yTop));
					labelPos ??= new LayoutPoint(nextX, (bottomA + topB) / 2);
				}
				else
				{
					requests.Add((col, yTop));
					requests.Add((nextX, yBot));
					labelPos ??= new LayoutPoint(col, (bottomA + topB) / 2);
				}
			}
			else if (toVirtual)
			{
				requests.Add((nextX, bottomA + Stub));
			}
			else
			{
				requests.Add((nextX, (bottomA + topB) / 2));
			}
		}

		var pts = new List<LayoutPoint> { new(srcPortX, srcBottom) };
		var curX = srcPortX;
		foreach (var (x, y) in requests)
		{
			if (Math.Abs(x - curX) < 0.01)
				continue;
			pts.Add(new LayoutPoint(curX, y));
			pts.Add(new LayoutPoint(x, y));
			curX = x;
		}
		pts.Add(new LayoutPoint(entryX, tgtTop));

		return Simplify(pts);
	}

	/// <summary>Drop duplicate points and middle points of straight runs.</summary>
	private static List<LayoutPoint> Simplify(List<LayoutPoint> pts)
	{
		var dedup = new List<LayoutPoint>(pts.Count);
		foreach (var p in pts)
		{
			if (dedup.Count > 0 && Math.Abs(dedup[^1].X - p.X) < 0.01 && Math.Abs(dedup[^1].Y - p.Y) < 0.01)
				continue;
			dedup.Add(p);
		}

		var result = new List<LayoutPoint>(dedup.Count);
		for (var i = 0; i < dedup.Count; i++)
		{
			if (i > 0 && i < dedup.Count - 1)
			{
				var a = result[^1];
				var b = dedup[i];
				var c = dedup[i + 1];
				var vertical = Math.Abs(a.X - b.X) < 0.01 && Math.Abs(b.X - c.X) < 0.01;
				var horizontal = Math.Abs(a.Y - b.Y) < 0.01 && Math.Abs(b.Y - c.Y) < 0.01;
				if (vertical || horizontal)
					continue;
			}
			result.Add(dedup[i]);
		}
		return result;
	}
}
