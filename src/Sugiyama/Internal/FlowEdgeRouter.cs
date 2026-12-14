namespace Sugiyama.Internal;

/// <summary>
/// Obstacle-aware orthogonal router for compound flowcharts. Works on the final absolute node/subgraph boxes:
/// ports are spread along the side facing the other end, a short stub leaves each port, and the stub ends are joined by
/// an A* search on a grid built from box borders (cost: length, bends, crossings, overlap with earlier routes, and a very
/// heavy cost for crossing subgraphs the edge does not belong to).
/// </summary>
internal static class FlowEdgeRouter
{
	internal sealed record Box(string Id, double X, double Y, double W, double H, PortOutline Outline, string? Member = null)
	{
		/// <summary>Node whose subgraph membership decides which subgraphs the edge may cross (differs from <see cref="Id"/> for subgraph borders).</summary>
		internal string MemberId => Member ?? Id;
		internal double Right => X + W;
		internal double Bottom => Y + H;
		internal double Cx => X + (W / 2);
		internal double Cy => Y + (H / 2);
	}

	internal sealed record GroupBox(string Id, double X, double Y, double W, double H, HashSet<string> NodeIds, double LabelW = 0, bool TitleAtEnd = false)
	{
		/// <summary>Where the title starts: the left end of the header, or the right end when lines want to come through the left.</summary>
		internal double TitleX => TitleAtEnd ? X + W - LabelW : X;
	}

	/// <summary>Roughly the width a group title takes in its header; the renderer places the title with the same figure.</summary>
	internal static double TitleWidth(string label, double groupWidth) => Math.Min(groupWidth, 20 + (label.Length * 7.8));

	internal sealed record RouteEdge(
		int Index,
		string Source,
		string Target,
		double LabelW,
		double LabelH,
		string? SourceGroup = null,
		string? TargetGroup = null
	)
	{
		/// <summary>Route produced by the level layout (ports aligned to label columns); used when it is collision-free.</summary>
		internal IReadOnlyList<LayoutPoint>? Hint { get; init; }

		internal LayoutPoint? HintLabel { get; init; }
	}

	private const double Stub = 22;
	private const double Margin = 8;
	private const double BendCost = 45;
	private const double CrossCost = 140;
	private const double OverlapCost = 40;
	private const double ForeignGroupCost = 450;
	private const double LeaveGroupCost = 45;

	// parallel runs closer than this read as one thick line
	private const double CrowdedGap = 7;

	// the search keeps new runs a little further than that from earlier ones, so a label pill fits between neighbours
	private const double RouteGap = 10;

	// 0 = right, 1 = down, 2 = left, 3 = up
	private static readonly int[] Dx = [1, 0, -1, 0];
	private static readonly int[] Dy = [0, 1, 0, -1];

	private sealed class Seg(double x0, double y0, double x1, double y1)
	{
		internal double X0 = x0, Y0 = y0, X1 = x1, Y1 = y1;
		internal bool Horizontal => IsHorizontal(Y0, Y1);
	}

	private sealed class Plan
	{
		internal RouteEdge Edge = null!;
		internal Box S = null!;
		internal Box T = null!;
		internal int SSide;
		internal int TSide;
		internal LayoutPoint SPort;
		internal LayoutPoint TPort;
		internal double SStub = Stub;
		internal List<LayoutPoint>? Fixed;
		internal bool NoHint;
		internal bool Back => SSide == TSide;
		internal double TStub = Stub;

		// the last grid search and the routed segments it ran against: a rip-up pass that leaves the others unchanged
		// asks the same question again, so the answer is reused
		internal double[]? SearchedAgainst;
		internal List<LayoutPoint>? SearchResult;
	}

	internal static List<LayoutEdgeResult> Route(
		IReadOnlyList<Box> boxes,
		IReadOnlyList<GroupBox> groups,
		IReadOnlyList<RouteEdge> edges,
		LayoutDirection direction
	)
	{
		var climbers = new List<Plan>();
		var byId = boxes.ToDictionary(b => b.Id, StringComparer.Ordinal);
		var results = new LayoutEdgeResult?[edges.Count];
		var plans = new List<Plan>();
		var vertical = direction is LayoutDirection.TD or LayoutDirection.BT;

		foreach (var e in edges)
		{
			if (!byId.TryGetValue(e.Source, out var s) || !byId.TryGetValue(e.Target, out var t))
			{
				results[e.Index] = new LayoutEdgeResult(e.Index, [new LayoutPoint(0, 0), new LayoutPoint(0, 0)], null);
				continue;
			}

			s = GroupEnd(s, e.SourceGroup, e.Target, groups);
			t = GroupEnd(t, e.TargetGroup, e.Source, groups);
			if (ReferenceEquals(s, t))
			{
				results[e.Index] = SelfLoop(e, s);
				continue;
			}

			var across = groups.Any(g => g.NodeIds.Contains(t.MemberId) && !g.NodeIds.Contains(s.MemberId));
			var (ss, ts) = ChooseSides(s, t, vertical, boxes, across);
			var plan = new Plan { Edge = e, S = s, T = t, SSide = ss, TSide = ts };
			plans.Add(plan);
			if (across && ss == 3 && ts == 1)
				climbers.Add(plan);
		}

		AngleIntoSmallTargets(plans);
		AssignPorts(plans, groups, boxes);

		foreach (var p in plans)
			ShrinkStubs(p);

		foreach (var p in plans.Where(p => p.Edge.Hint is not null && !p.NoHint))
		{
			// the hint's ends stay with the slots the ports were given: a route that lands elsewhere on the side is searched afresh
			if (AcceptHint(p, boxes, groups) is { } fixedPts && Near(fixedPts[0], p.SPort) && Near(fixedPts[^1], p.TPort) && ShortEndShortfall(fixedPts) == 0)
			{
				p.Fixed = fixedPts;
				p.SPort = fixedPts[0];
				p.TPort = fixedPts[^1];
			}
		}

		// the grid is only built once an edge needs a search: most edges take their hint or canonical route
		Grid? grid = null;
		var routed = new List<Seg>();
		var placedLabels = new List<(double X0, double Y0, double X1, double Y1)>();
		var polylines = new Dictionary<int, List<LayoutPoint>>();

		foreach (var p in plans.Where(p => p.Fixed is not null))
		{
			polylines[p.Edge.Index] = p.Fixed!;
			for (var i = 0; i < p.Fixed!.Count - 1; i++)
				routed.Add(new Seg(p.Fixed[i].X, p.Fixed[i].Y, p.Fixed[i + 1].X, p.Fixed[i + 1].Y));
		}

		var ordered = plans.Where(p => p.Fixed is null).OrderBy(p => Math.Abs(p.SPort.X - p.TPort.X) + Math.Abs(p.SPort.Y - p.TPort.Y)).ToList();
		var segsOf = new Dictionary<int, List<Seg>>();
		// pass 0 routes greedily; later passes rip each edge up and re-route it against all the others
		for (var pass = 0; pass < 3; pass++)
		{
			foreach (var p in ordered)
			{
				if (segsOf.TryGetValue(p.Edge.Index, out var old))
					_ = routed.RemoveAll(old.Contains);
				var pts = Canonical(p, boxes, groups, routed) ?? (grid ??= new Grid(boxes, groups, plans)).Find(p, groups, routed) ?? Fallback(p);
				pts = Straighten(Simplify(pts), p, plans, groups);
				polylines[p.Edge.Index] = pts;
				var mine = new List<Seg>();
				for (var i = 0; i < pts.Count - 1; i++)
					mine.Add(new Seg(pts[i].X, pts[i].Y, pts[i + 1].X, pts[i + 1].Y));
				segsOf[p.Edge.Index] = mine;
				routed.AddRange(mine);
			}
			if (plans.Count > 60)
				break;
		}
		grid?.Release();
		GoRoundWhereBetter(climbers, plans, polylines, routed, segsOf, boxes, groups, vertical);

		foreach (var p in plans)
			polylines[p.Edge.Index] = ReduceBends(polylines[p.Edge.Index], p, boxes, groups);
		foreach (var p in plans.Where(p => p.Fixed is not null))
			polylines[p.Edge.Index] = Straighten(polylines[p.Edge.Index], p, plans, groups);
		UniformJogs(plans, polylines, boxes, groups);
		MinimiseTurns(plans, polylines, boxes, groups);
		SeparateLanes(plans, polylines, boxes, groups);

		// labels are placed against the final routes: the passes above moved runs the search had laid down
		var finalSegs = new List<Seg>();
		foreach (var pts in polylines.Values)
		{
			for (var i = 0; i < pts.Count - 1; i++)
				finalSegs.Add(new Seg(pts[i].X, pts[i].Y, pts[i + 1].X, pts[i + 1].Y));
		}

		foreach (var p in plans)
		{
			var pts = polylines[p.Edge.Index];
			var label = p.Edge.LabelW > 0
				? PlaceLabel(pts, p.Edge, boxes, groups, placedLabels, finalSegs, p.Fixed is not null ? p.Edge.HintLabel : null)
				: null;
			results[p.Edge.Index] = new LayoutEdgeResult(p.Edge.Index, pts, label);
		}

		return results.Where(r => r is not null).Select(r => r!).ToList();
	}

	// An edge that wanders (three or more bends) is replaced by the cheapest simple route between its two ports: a Z (two bends) or
	// an L (one bend) that leaves and enters through the ports' sides. A candidate must be valid (clear of boxes and foreign
	// groups) and cost less than the wandering route by length, bends, crossings and runs shared with other edges.
	// How far the first and the last run of a route fall short of MinEnd: an arrowhead and a corner need that much straight line.
	// A route with a single run has no turn to speak of.
	// A line that climbs into another group runs straight between the boxes, or goes round by their sides. Neither is right for
	// every line, so one that crosses something is searched again by the sides, alone against all the others, and keeps the
	// way that draws better: a crossing costs as much as a few turns.
	private static void GoRoundWhereBetter(
		List<Plan> climbers,
		List<Plan> plans,
		Dictionary<int, List<LayoutPoint>> polylines,
		List<Seg> routed,
		Dictionary<int, List<Seg>> segsOf,
		IReadOnlyList<Box> boxes,
		IReadOnlyList<GroupBox> groups,
		bool vertical
	)
	{
		const int perCrossing = 4;

		static List<Seg> SegsOf(List<LayoutPoint> pts) =>
			Enumerable.Range(0, pts.Count - 1).Select(i => new Seg(pts[i].X, pts[i].Y, pts[i + 1].X, pts[i + 1].Y)).ToList();

		static int Crossed(List<Seg> own, List<Seg> others) => own.Sum(a => others.Count(b => SegmentsCross(a, b) || SegmentsCross(b, a)));

		var tries = new List<(Plan Plan, Plan Round)>();
		foreach (var p in climbers.Where(p => p.Fixed is null))
		{
			var (ss, ts) = ChooseSides(p.S, p.T, vertical, boxes, acrossGroups: false);
			var round = new Plan { Edge = p.Edge, S = p.S, T = p.T, SSide = ss, TSide = ts };
			round.SPort = PortOn(p.S, ss, 0.5);
			round.TPort = PortOn(p.T, ts, 0.5);
			ShrinkStubs(round);
			tries.Add((p, round));
		}

		if (tries.Count == 0)
			return;

		static double Length(List<LayoutPoint> pts) =>
			Enumerable.Range(0, pts.Count - 1).Sum(i => Math.Abs(pts[i + 1].X - pts[i].X) + Math.Abs(pts[i + 1].Y - pts[i].Y));

		var grid = new Grid(boxes, groups, [.. plans, .. tries.Select(t => t.Round)]);
		foreach (var (p, round) in tries)
		{
			var index = p.Edge.Index;
			var current = polylines[index];
			var others = segsOf.Where(kv => kv.Key != index).SelectMany(kv => kv.Value).Concat(routed.Except(segsOf.Values.SelectMany(v => v))).ToList();
			var mine = SegsOf(current);
			var crossed = Crossed(mine, others);
			if (crossed == 0 || grid.Find(round, groups, others) is not { } found)
				continue;
			var path = Straighten(Simplify(found), round, plans, groups);
			var theirs = SegsOf(path);
			// going round must not become a tour: a couple of turns and a third longer at most
			if (path.Count > current.Count + 2 || Length(path) > 1.3 * Length(current))
				continue;
			if ((perCrossing * Crossed(theirs, others)) + path.Count >= (perCrossing * crossed) + current.Count)
				continue;

			(p.SSide, p.TSide, p.SPort, p.TPort, p.SStub, p.TStub) = (round.SSide, round.TSide, round.SPort, round.TPort, round.SStub, round.TStub);
			_ = routed.RemoveAll(mine.Contains);
			routed.AddRange(theirs);
			polylines[index] = path;
			segsOf[index] = theirs;
		}

		grid.Release();
	}

	private static double ShortEndShortfall(List<LayoutPoint> pts)
	{
		if (pts.Count < 3)
			return 0;
		var first = Math.Abs(pts[1].X - pts[0].X) + Math.Abs(pts[1].Y - pts[0].Y);
		var last = Math.Abs(pts[^1].X - pts[^2].X) + Math.Abs(pts[^1].Y - pts[^2].Y);
		return Math.Max(0, MinEnd - first) + Math.Max(0, MinEnd - last);
	}

	private static void MinimiseTurns(List<Plan> plans, Dictionary<int, List<LayoutPoint>> polylines, IReadOnlyList<Box> boxes, IReadOnlyList<GroupBox> groups)
	{
		static (double X, double Y) Normal(int side) => side switch
		{
			0 => (1, 0),
			1 => (0, 1),
			2 => (-1, 0),
			_ => (0, -1),
		};

		static bool Leaves(LayoutPoint a, LayoutPoint b, (double X, double Y) n) => ((b.X - a.X) * n.X) + ((b.Y - a.Y) * n.Y) > 0.5;

		static bool Enters(LayoutPoint a, LayoutPoint b, (double X, double Y) n) => ((b.X - a.X) * n.X) + ((b.Y - a.Y) * n.Y) < -0.5;

		// a run through a group's title is worse than any detour: it hides the title
		int TitleHits(List<LayoutPoint> pts)
		{
			var hits = 0;
			for (var i = 0; i + 1 < pts.Count; i++)
			{
				double x0 = Math.Min(pts[i].X, pts[i + 1].X), x1 = Math.Max(pts[i].X, pts[i + 1].X);
				double y0 = Math.Min(pts[i].Y, pts[i + 1].Y), y1 = Math.Max(pts[i].Y, pts[i + 1].Y);
				foreach (var g in groups)
				{
					if (g.LabelW > 0 && x1 > g.TitleX + 2 && x0 < g.TitleX + g.LabelW && y1 > g.Y + 2 && y0 < g.Y + 28)
						hits++;
				}
			}

			return hits;
		}

		double Cost(int owner, List<LayoutPoint> pts)
		{
			double cost = (BendCost * Math.Max(0, pts.Count - 2)) + (TitleCost * TitleHits(pts)) + (ShortEndCost * ShortEndShortfall(pts));
			for (var i = 0; i + 1 < pts.Count; i++)
			{
				var a = pts[i];
				var b = pts[i + 1];
				cost += Math.Abs(b.X - a.X) + Math.Abs(b.Y - a.Y);
				var horizontal = IsHorizontal(a.Y, b.Y);
				foreach (var (other, opts) in polylines)
				{
					if (other == owner)
						continue;
					for (var j = 0; j + 1 < opts.Count; j++)
					{
						var c = opts[j];
						var d = opts[j + 1];
						if (horizontal != IsHorizontal(c.Y, d.Y))
						{
							if (SegmentsCross(a, b, c, d))
								cost += CrossCost;
							continue;
						}

						var near = horizontal ? Math.Abs(a.Y - c.Y) < CrowdedGap : Math.Abs(a.X - c.X) < CrowdedGap;
						if (!near)
							continue;
						var shared = horizontal
							? Math.Min(Math.Max(a.X, b.X), Math.Max(c.X, d.X)) - Math.Max(Math.Min(a.X, b.X), Math.Min(c.X, d.X))
							: Math.Min(Math.Max(a.Y, b.Y), Math.Max(c.Y, d.Y)) - Math.Max(Math.Min(a.Y, b.Y), Math.Min(c.Y, d.Y));
						if (shared > 6)
							cost += 250 + (shared * 3);
					}
				}
			}

			return cost;
		}

		foreach (var p in plans.Where(p => p.Fixed is null && p.Edge.LabelW <= 0).OrderBy(p => p.Edge.Index))
		{
			var current = polylines[p.Edge.Index];
			var needsFix = TitleHits(current) > 0 || ShortEndShortfall(current) > 0;
			if (current.Count < 5 && !needsFix)
				continue;
			var a = current[0];
			var b = current[^1];
			var ns = Normal(p.SSide);
			var nt = Normal(p.TSide);
			var candidates = new List<List<LayoutPoint>>();
			var sHorizontal = p.SSide is 0 or 2;
			var tHorizontal = p.TSide is 0 or 2;
			if (sHorizontal && tHorizontal)
			{
				// Z with a vertical channel: its x comes from the middle of the gap, or from one of the edge's own vertical runs
				var xs = new List<double> { (a.X + b.X) / 2, a.X + (ns.X * Stub), b.X + (nt.X * Stub) };
				foreach (var pts in polylines.Values)
				{
					for (var i = 1; i + 2 < pts.Count; i++)
					{
						if (Math.Abs(pts[i].X - pts[i + 1].X) < 0.5)
							xs.Add(pts[i].X);
					}
				}

				var lo = Math.Min(a.X, b.X);
				var hi = Math.Max(a.X, b.X);
				foreach (var x in xs.Where(x => x >= lo && x <= hi).Select(x => Math.Round(x, 1)).Distinct())
					candidates.Add([a, new LayoutPoint(x, a.Y), new LayoutPoint(x, b.Y), b]);
			}
			else if (!sHorizontal && !tHorizontal)
			{
				var ys = new List<double> { (a.Y + b.Y) / 2, a.Y + (ns.Y * Stub), b.Y + (nt.Y * Stub) };
				foreach (var pts in polylines.Values)
				{
					for (var i = 1; i + 2 < pts.Count; i++)
					{
						if (Math.Abs(pts[i].Y - pts[i + 1].Y) < 0.5)
							ys.Add(pts[i].Y);
					}
				}

				var lo = Math.Min(a.Y, b.Y);
				var hi = Math.Max(a.Y, b.Y);
				foreach (var y in ys.Where(y => y >= lo && y <= hi).Select(y => Math.Round(y, 1)).Distinct())
					candidates.Add([a, new LayoutPoint(a.X, y), new LayoutPoint(b.X, y), b]);
			}
			else
			{
				candidates.Add(sHorizontal ? [a, new LayoutPoint(b.X, a.Y), b] : [a, new LayoutPoint(a.X, b.Y), b]);
			}

			var hidesTitle = needsFix;
			var best = current;
			var bestCost = Cost(p.Edge.Index, current);
			foreach (var raw in candidates)
			{
				var c = Simplify(raw);
				if ((c.Count >= current.Count && !hidesTitle) || !Leaves(c[0], c[1], ns) || !Enters(c[^2], c[^1], nt))
					continue;
				// a stub that is too short to read as a turn
				if (
					c.Count > 2 &&
					(Math.Abs(c[1].X - c[0].X) + Math.Abs(c[1].Y - c[0].Y) < 12 || Math.Abs(c[^1].X - c[^2].X) + Math.Abs(c[^1].Y - c[^2].Y) < 12)
				)
					continue;
				// length and bends alone already cost too much
				var floor = BendCost * (c.Count - 2);
				for (var i = 0; i + 1 < c.Count; i++)
					floor += Math.Abs(c[i + 1].X - c[i].X) + Math.Abs(c[i + 1].Y - c[i].Y);
				if (floor >= bestCost)
					continue;
				if (ValidatePath(p, c, boxes, groups) is not { } ok)
					continue;
				var cost = Cost(p.Edge.Index, ok);
				if (cost < bestCost)
				{
					best = ok;
					bestCost = cost;
				}
			}

			polylines[p.Edge.Index] = best;
		}
	}

	// Two edges whose runs lie almost on the same line (closer than a crowded gap) and overlap read as one line. The interior
	// run of one of them moves sideways until they are apart again, when the moved route is still valid and clear of the others.
	private const double MinEnd = 20;
	private const double ShortEndCost = 12;
	private const double MaxPortShift = 11;
	// a line that bends and comes back, by no more than this, is made straight by moving a port off its slot
	private const double StraightenJog = 60;
	private const double PortSlide = 25;
	private const double TinyJog = 12;
	private const double TitleCost = 500;
	private const double LaneShare = 28;

	private static void SeparateLanes(List<Plan> plans, Dictionary<int, List<LayoutPoint>> polylines, IReadOnlyList<Box> boxes, IReadOnlyList<GroupBox> groups)
	{
		static bool Horizontal(LayoutPoint a, LayoutPoint b) => Math.Abs(a.Y - b.Y) < 0.5 && Math.Abs(a.X - b.X) >= 0.5;

		static bool Vertical(LayoutPoint a, LayoutPoint b) => Math.Abs(a.X - b.X) < 0.5 && Math.Abs(a.Y - b.Y) >= 0.5;

		var planOf = plans.ToDictionary(x => x.Edge.Index);

		// how many runs of other edges this route crosses
		int CrossCount(int owner, List<LayoutPoint> route)
		{
			var count = 0;
			for (var i = 0; i + 1 < route.Count; i++)
			{
				var a = route[i];
				var b = route[i + 1];
				foreach (var (other, opts) in polylines)
				{
					if (other == owner)
						continue;
					for (var j = 0; j + 1 < opts.Count; j++)
					{
						if (SegmentsCross(a, b, opts[j], opts[j + 1]))
							count++;
					}
				}
			}

			return count;
		}


		// does run i of `pts` overlap a nearly collinear run of another edge? Edges that leave one box fan out of one trunk on
		// purpose (with matched jogs), and edges that arrive at one box may share the stub next to it.
		bool Clashes(int owner, List<LayoutPoint> pts, int i)
		{
			var mine = planOf[owner];
			var a0 = pts[i];
			var a1 = pts[i + 1];
			var horizontal = Horizontal(a0, a1);
			if (!horizontal && !Vertical(a0, a1))
				return false;
			foreach (var (other, opts) in polylines)
			{
				if (other == owner)
					continue;
				for (var j = 0; j + 1 < opts.Count; j++)
				{
					var b0 = opts[j];
					var b1 = opts[j + 1];
					double lo;
					double hi;
					if (horizontal)
					{
						if (!Horizontal(b0, b1) || Math.Abs(a0.Y - b0.Y) >= CrowdedGap)
							continue;
						lo = Math.Max(Math.Min(a0.X, a1.X), Math.Min(b0.X, b1.X));
						hi = Math.Min(Math.Max(a0.X, a1.X), Math.Max(b0.X, b1.X));
					}
					else
					{
						if (!Vertical(b0, b1) || Math.Abs(a0.X - b0.X) >= CrowdedGap)
							continue;
						lo = Math.Max(Math.Min(a0.Y, a1.Y), Math.Min(b0.Y, b1.Y));
						hi = Math.Min(Math.Max(a0.Y, a1.Y), Math.Max(b0.Y, b1.Y));
					}

					if (hi - lo <= 6)
						continue;
					return true;
				}
			}

			return false;
		}

		for (var round = 0; round < 3; round++)
		{
			var changed = false;
			// an edge that fans out with siblings keeps its jog matched to theirs: it moves only when no lone edge could
			foreach (var p in plans.OrderBy(p => plans.Count(q => ReferenceEquals(q.S, p.S)) > 1 ? 1 : 0).ThenBy(p => p.Edge.Index))
			{
				var pts = polylines[p.Edge.Index];
				// a clash on the first or last run (they belong to a port and cannot move) is cured by moving the channel next to it
				for (var i = 0; i + 1 < pts.Count; i++)
				{
					if (!Clashes(p.Edge.Index, pts, i))
						continue;
					var m = i == 0 ? 1 : (i == pts.Count - 2 ? pts.Count - 3 : i);
					if (m < 1 || m + 2 > pts.Count - 1)
						continue;
					var horizontal = Horizontal(pts[m], pts[m + 1]);
					foreach (var d in new[] { 8d, -8d, 14d, -14d, 20d, -20d })
					{
						var moved = pts.ToList();
						moved[m] = horizontal ? new LayoutPoint(pts[m].X, pts[m].Y + d) : new LayoutPoint(pts[m].X + d, pts[m].Y);
						moved[m + 1] = horizontal ? new LayoutPoint(pts[m + 1].X, pts[m + 1].Y + d) : new LayoutPoint(pts[m + 1].X + d, pts[m + 1].Y);
						// the neighbouring runs keep their direction and stay long enough to read as a turn: MinEnd next to a port
						var before = horizontal ? pts[m].Y - pts[m - 1].Y : pts[m].X - pts[m - 1].X;
						var after = horizontal ? moved[m].Y - pts[m - 1].Y : moved[m].X - pts[m - 1].X;
						var beforeNext = horizontal ? pts[m + 2].Y - pts[m + 1].Y : pts[m + 2].X - pts[m + 1].X;
						var afterNext = horizontal ? pts[m + 2].Y - moved[m + 1].Y : pts[m + 2].X - moved[m + 1].X;
						var minBefore = m - 1 == 0 ? MinEnd : 10;
						var minAfter = m + 2 == pts.Count - 1 ? MinEnd : 10;
						if (
							Math.Sign(before) != Math.Sign(after) || Math.Abs(after) < minBefore || Math.Sign(beforeNext) != Math.Sign(afterNext) || Math.Abs(
								afterNext
							) < minAfter
						)
							continue;
						if (ValidatePath(p, moved, boxes, groups) is null || Clashes(p.Edge.Index, moved, m) || Clashes(p.Edge.Index, moved, i))
							continue;
						polylines[p.Edge.Index] = pts = moved;
						changed = true;
						break;
					}
				}
			}

			if (!changed)
				break;
		}

		// A jog narrower than a corner radius reads as a kink. Where a detour has one, the run on one side of it moves a little so
		// the jog is wide enough to read as a turn, when the moved route stays valid and clear. Fan-outs keep their matched jogs.
		foreach (var p in plans.Where(p => plans.Count(q => ReferenceEquals(q.S, p.S)) == 1).OrderBy(p => p.Edge.Index))
		{
			var pts = polylines[p.Edge.Index];
			for (var i = 1; i + 1 <= pts.Count - 2; i++)
			{
				var horizontal = Horizontal(pts[i], pts[i + 1]);
				if (!horizontal && !Vertical(pts[i], pts[i + 1]))
					continue;
				var run = horizontal ? pts[i + 1].X - pts[i].X : pts[i + 1].Y - pts[i].Y;
				if (Math.Abs(run) >= TinyJog)
					continue;
				var grow = (TinyJog + 0.5 - Math.Abs(run)) * Math.Sign(run);

				LayoutPoint Shift(LayoutPoint q, double d) => horizontal ? new LayoutPoint(q.X + d, q.Y) : new LayoutPoint(q.X, q.Y + d);

				// widen the jog by moving the run after it (points i+1, i+2) or the run before it (points i-1, i)
				var options = new List<(int A, int B, double D, int Near, int Far, int Anchor)>();
				if (i + 2 <= pts.Count - 2)
					options.Add((i + 1, i + 2, grow, i + 2, i + 3, i + 2));
				if (i - 1 >= 1)
					options.Add((i - 1, i, -grow, i - 1, i - 2, i - 1));
				foreach (var (a, b, d, near, far, _) in options)
				{
					var moved = pts.ToList();
					moved[a] = Shift(pts[a], d);
					moved[b] = Shift(pts[b], d);
					// the run that borders the moved one keeps its direction and stays long enough to read
					var beforeLen = horizontal ? pts[near].X - pts[far].X : pts[near].Y - pts[far].Y;
					var afterLen = horizontal ? moved[near].X - pts[far].X : moved[near].Y - pts[far].Y;
					if (Math.Sign(beforeLen) != Math.Sign(afterLen) || Math.Abs(afterLen) < 10)
						continue;
					// a route that already breaks a rule (it passes a title) is not held to it for a nudge of a couple of pixels
					if (ValidatePath(p, pts.ToList(), boxes, groups) is not null && ValidatePath(p, moved, boxes, groups) is null)
						continue;
					var clash = false;
					for (var k = Math.Min(a, i) - 1; k <= Math.Max(b, i + 1) && !clash; k++)
					{
						if (k >= 0 && k + 1 < moved.Count)
							clash = Clashes(p.Edge.Index, moved, k);
					}

					if (clash || CrossCount(p.Edge.Index, moved) > CrossCount(p.Edge.Index, pts))
						continue;
					polylines[p.Edge.Index] = pts = moved;
					break;
				}
			}
		}

		// A run that leaves a box or arrives at one needs MinEnd of straight line before the first turn. Where a channel hugs the
		// box, the channel slides back to leave that room, when the route stays valid and clear.
		foreach (var p in plans.Where(p => p.Fixed is null).OrderBy(p => p.Edge.Index))
		{
			var pts = polylines[p.Edge.Index];
			if (pts.Count < 4)
				continue;
			foreach (var atEnd in new[] { false, true })
			{
				var n = pts.Count;
				var (tip, corner, a, b, beyond) = atEnd ? (n - 1, n - 2, n - 3, n - 2, n - 4) : (0, 1, 1, 2, 3);
				if (beyond < 0 || beyond >= n)
					continue;
				var run = Math.Abs(pts[corner].X - pts[tip].X) + Math.Abs(pts[corner].Y - pts[tip].Y);
				if (run >= MinEnd - 0.5)
					continue;
				var vertical = Math.Abs(pts[corner].X - pts[tip].X) < 0.5;
				var sign = vertical ? Math.Sign(pts[corner].Y - pts[tip].Y) : Math.Sign(pts[corner].X - pts[tip].X);
				if (sign == 0)
					continue;
				var d = sign * (MinEnd + 0.5 - run);
				var moved = pts.ToList();
				if (atEnd)
				{
					// the channel (points n-3 and n-2) slides away from the tip, the way the corner lies from it
					moved[n - 3] = vertical ? new LayoutPoint(pts[n - 3].X, pts[n - 3].Y + d) : new LayoutPoint(pts[n - 3].X + d, pts[n - 3].Y);
					moved[n - 2] = vertical ? new LayoutPoint(pts[n - 2].X, pts[n - 2].Y + d) : new LayoutPoint(pts[n - 2].X + d, pts[n - 2].Y);
				}
				else
				{
					moved[1] = vertical ? new LayoutPoint(pts[1].X, pts[1].Y + d) : new LayoutPoint(pts[1].X + d, pts[1].Y);
					moved[2] = vertical ? new LayoutPoint(pts[2].X, pts[2].Y + d) : new LayoutPoint(pts[2].X + d, pts[2].Y);
				}

				// the run next to the channel keeps its direction and stays long enough to read as a turn
				var nb = atEnd ? n - 4 : 3;
				var anchor = atEnd ? n - 3 : 2;
				var before = vertical ? pts[anchor].Y - pts[nb].Y : pts[anchor].X - pts[nb].X;
				var after = vertical ? moved[anchor].Y - pts[nb].Y : moved[anchor].X - pts[nb].X;
				if (Math.Sign(before) != Math.Sign(after) || Math.Abs(after) < 10)
					continue;
				if (ValidatePath(p, pts.ToList(), boxes, groups) is not null && ValidatePath(p, moved, boxes, groups) is null)
					continue;
				// a second channel stacked just beyond the first makes way, by as much
				var pushed = Stacked(p.Edge.Index, moved, atEnd ? n - 3 : 1) is { } near
					? Push(near.Other, near.Run, vertical ? 0 : d, vertical ? d : 0)
					: null;
				var clash = false;
				for (var k = 0; k + 1 < moved.Count && !clash; k++)
					clash = Clashes(p.Edge.Index, moved, k);
				if (clash || CrossCount(p.Edge.Index, moved) > CrossCount(p.Edge.Index, pts))
				{
					pushed?.Undo();
					continue;
				}

				polylines[p.Edge.Index] = pts = moved;
			}
		}

		// the middle run of another line that run k of this route would now crowd
		(Plan Other, int Run)? Stacked(int owner, List<LayoutPoint> route, int k)
		{
			var level = Horizontal(route[k], route[k + 1]);
			foreach (var q in plans.Where(q => q.Fixed is null && q.Edge.Index != owner).OrderBy(q => q.Edge.Index))
			{
				var pts = polylines[q.Edge.Index];
				for (var j = 1; j + 2 < pts.Count; j++)
				{
					if (Horizontal(pts[j], pts[j + 1]) != level)
						continue;
					var apart = level ? Math.Abs(pts[j].Y - route[k].Y) : Math.Abs(pts[j].X - route[k].X);
					var shared = level
						? Math.Min(Math.Max(pts[j].X, pts[j + 1].X), Math.Max(route[k].X, route[k + 1].X)) - Math.Max(
							Math.Min(pts[j].X, pts[j + 1].X),
							Math.Min(route[k].X, route[k + 1].X)
						)
						: Math.Min(Math.Max(pts[j].Y, pts[j + 1].Y), Math.Max(route[k].Y, route[k + 1].Y)) - Math.Max(
							Math.Min(pts[j].Y, pts[j + 1].Y),
							Math.Min(route[k].Y, route[k + 1].Y)
						);
					if (apart < CrowdedGap && shared > 6)
						return (q, j);
				}
			}

			return null;
		}

		Pushed? Push(Plan q, int j, double dx, double dy)
		{
			var pts = polylines[q.Edge.Index];
			var moved = pts.ToList();
			moved[j] = new LayoutPoint(pts[j].X + dx, pts[j].Y + dy);
			moved[j + 1] = new LayoutPoint(pts[j + 1].X + dx, pts[j + 1].Y + dy);
			if (
				!KeepsShape(pts, moved, j - 1) || !KeepsShape(pts, moved, j + 1) || CrossCount(q.Edge.Index, moved) > CrossCount(q.Edge.Index, pts) ||
				!Sound(q, pts, moved)
			)
				return null;
			polylines[q.Edge.Index] = moved;
			return new Pushed(() => polylines[q.Edge.Index] = pts);
		}

		// Two port runs that sit side by side closer than CrowdedGap read as one thick line. A port nudges a few pixels along its
		// side to open the gap, when the box is a rectangle and the moved route stays valid and clear of every other run.
		foreach (var p in plans.Where(p => p.Fixed is null).OrderBy(p => p.Edge.Index))
		{
			var pts = polylines[p.Edge.Index];
			if (pts.Count < 4)
				continue;
			foreach (var atEnd in new[] { false, true })
			{
				var n = pts.Count;
				var (tip, next, seg) = atEnd ? (n - 1, n - 2, n - 2) : (0, 1, 0);
				var box = atEnd ? p.T : p.S;
				if (box.Outline != PortOutline.Rectangle || !Clashes(p.Edge.Index, pts, seg))
					continue;
				var vertical = Math.Abs(pts[tip].X - pts[next].X) < 0.5;
				foreach (var d in new[] { 4d, -4d, 8d, -8d })
				{
					var at = (vertical ? pts[tip].X : pts[tip].Y) + d;
					var lo = (vertical ? box.X : box.Y) + 6;
					var hi = (vertical ? box.Right : box.Bottom) - 6;
					if (at < lo || at > hi)
						continue;
					var moved = pts.ToList();
					moved[tip] = vertical ? new LayoutPoint(pts[tip].X + d, pts[tip].Y) : new LayoutPoint(pts[tip].X, pts[tip].Y + d);
					moved[next] = vertical ? new LayoutPoint(pts[next].X + d, pts[next].Y) : new LayoutPoint(pts[next].X, pts[next].Y + d);
					// the channel after the run keeps its direction and stays long enough to read
					var far = atEnd ? n - 3 : 2;
					var before = vertical ? pts[far].X - pts[next].X : pts[far].Y - pts[next].Y;
					var after = vertical ? pts[far].X - moved[next].X : pts[far].Y - moved[next].Y;
					if (Math.Sign(before) != Math.Sign(after) || Math.Abs(after) < 10)
						continue;
					if (ValidatePath(p, pts.ToList(), boxes, groups) is not null && ValidatePath(p, moved, boxes, groups) is null)
						continue;
					var clash = false;
					for (var k = 0; k + 1 < moved.Count && !clash; k++)
						clash = Clashes(p.Edge.Index, moved, k);
					if (clash || CrossCount(p.Edge.Index, moved) > CrossCount(p.Edge.Index, pts))
						continue;
					polylines[p.Edge.Index] = pts = moved;
					break;
				}
			}
		}

		// A line that already runs towards a box from the left or the right, and would turn twice to come in through the top or
		// the bottom, comes in through the side instead: one turn fewer. Only a plain rectangle takes a side port, and only at the
		// middle of that side.
		// (a line that climbs still arrives through the bottom: that is its own rule; it may leave through a side)
		foreach (var p in plans.Where(p => p.Fixed is null && p.Edge.LabelW <= 0).OrderBy(p => p.Edge.Index))
		{
			foreach (var atTarget in new[] { true, false })
			{
				if (atTarget && (p.SSide == 3 || p.TSide == 1))
					continue;
				var box = atTarget ? p.T : p.S;
				if (box.Outline != PortOutline.Rectangle || box.Id.StartsWith('\u0002'))
					continue;
				var original = polylines[p.Edge.Index];
				var work = atTarget ? original.ToList() : Enumerable.Reverse(original).ToList();
				var n = work.Count;
				if (n < 4)
					continue;
				LayoutPoint tip = work[n - 1], c = work[n - 2], b = work[n - 3], a = work[n - 4];
				if (!(Vertical(tip, c) && Horizontal(c, b) && Vertical(b, a)))
					continue;
				var left = b.X < box.X - MinEnd;
				var right = b.X > box.Right + MinEnd;
				if (!left && !right)
					continue;
				var side = left ? 2 : 0;
				var sideX = left ? box.X : box.Right;
				var y = box.Cy;
				// the run before the channel keeps its direction and stays long enough to read
				if (Math.Sign(y - a.Y) != Math.Sign(b.Y - a.Y) || Math.Abs(y - a.Y) < MinEnd)
					continue;
				// a side that already has a port keeps its equal spacing: only an empty side takes the new one, at its middle
				if (plans.Any(q => !ReferenceEquals(q, p) && ((q.S.Id == box.Id && q.SSide == side) || (q.T.Id == box.Id && q.TSide == side))))
					continue;
				var moved = work.Take(n - 3).ToList();
				moved.Add(new LayoutPoint(b.X, y));
				moved.Add(new LayoutPoint(sideX, y));
				var forward = atTarget ? moved : Enumerable.Reverse(moved).ToList();
				if (ValidatePath(p, forward.ToList(), boxes, groups) is null)
					continue;
				var clash = false;
				for (var k = 0; k + 1 < forward.Count && !clash; k++)
					clash = Clashes(p.Edge.Index, forward, k);
				// a shorter way in is not worth a line that crosses more of the others
				if (clash || CrossCount(p.Edge.Index, forward) > CrossCount(p.Edge.Index, original))
					continue;
				polylines[p.Edge.Index] = forward;
				if (atTarget)
					p.TSide = side;
				else
					p.SSide = side;
			}
		}

		// A line that goes out of the bottom, round, and into the top of a box below takes four turns. Side to side takes two, when
		// both sides are free.
		foreach (var p in plans.Where(p => p.Fixed is null && p.Edge.LabelW <= 0).OrderBy(p => p.Edge.Index))
		{
			var original = polylines[p.Edge.Index];
			if (
				original.Count < 6 || p.SSide != 1 || p.TSide != 3 || p.S.Outline != PortOutline.Rectangle || p.T.Outline != PortOutline.Rectangle || p
					.S
					.Id
					.StartsWith('\u0002') || p.T.Id.StartsWith('\u0002')
			)
				continue;
			// only round a box that is in the way: two neighbours belong on a straight line, however this one got bent
			if (!boxes.Any(o => o.Y >= p.S.Bottom && o.Bottom <= p.T.Y && o.X < Math.Max(p.S.Right, p.T.Right) && o.Right > Math.Min(p.S.X, p.T.X)))
				continue;
			foreach (var side in new[] { 0, 2 })
			{
				if (
					plans.Any(
						q => !ReferenceEquals(q, p) && new[] { (q.S.Id, q.SSide), (q.T.Id, q.TSide) }.Any(e => e == (p.S.Id, side) || e == (p.T.Id, side))
					)
				)
					continue;
				var (from, to) = side == 0 ? (p.S.Right, p.T.Right) : (p.S.X, p.T.X);
				var x = side == 0
					? Math.Max(original.Max(q => q.X), Math.Max(from, to) + MinEnd)
					: Math.Min(original.Min(q => q.X), Math.Min(from, to) - MinEnd);
				List<LayoutPoint> moved = [new(from, p.S.Cy), new(x, p.S.Cy), new(x, p.T.Cy), new(to, p.T.Cy)];
				if (
					ValidatePath(p, moved.ToList(), boxes, groups) is null || RunsUnderTitle(moved) || CrossCount(p.Edge.Index, moved) > CrossCount(
						p.Edge.Index,
						original
					)
				)
					continue;
				var clash = false;
				for (var k = 0; k + 1 < moved.Count && !clash; k++)
					clash = Clashes(p.Edge.Index, moved, k);
				if (clash)
					continue;
				polylines[p.Edge.Index] = moved;
				(p.SSide, p.TSide) = (side, side);
				break;
			}
		}

		bool RunsUnderTitle(List<LayoutPoint> pts) =>
			Enumerable.Range(0, pts.Count - 1).Any(
				i => groups.Any(
					g => g.LabelW > 0 && Math.Max(pts[i].X, pts[i + 1].X) > g.TitleX + 2 && Math.Min(pts[i].X, pts[i + 1].X) < g.TitleX + g.LabelW && Math.Max(
						pts[i].Y,
						pts[i + 1].Y
					) > g.Y + 2 && Math.Min(pts[i].Y, pts[i + 1].Y) < g.Y + 28
				)
			);

		// A side that is left with one port (another one went to a side entry) has it back at the middle, when the line has a
		// channel to absorb the move: a straight line stays as it is.
		foreach (var p in plans.Where(p => p.Fixed is null).OrderBy(p => p.Edge.Index))
		{
			foreach (var atEnd in new[] { false, true })
			{
				var pts = polylines[p.Edge.Index];
				var n = pts.Count;
				if (n < 4)
					continue;
				var box = atEnd ? p.T : p.S;
				var side = atEnd ? p.TSide : p.SSide;
				if (box.Outline != PortOutline.Rectangle || box.Id.StartsWith('\u0002') || side is 0 or 2)
					continue;
				if (plans.Count(q => (q.S.Id == box.Id && q.SSide == side) || (q.T.Id == box.Id && q.TSide == side)) != 1)
					continue;
				var (tip, next, far) = atEnd ? (n - 1, n - 2, n - 3) : (0, 1, 2);
				if (Math.Abs(pts[tip].X - pts[next].X) >= 0.5)
					continue;
				var d = box.Cx - pts[tip].X;
				if (Math.Abs(d) is < 1 or > 30)
					continue;
				var moved = pts.ToList();
				moved[tip] = new LayoutPoint(pts[tip].X + d, pts[tip].Y);
				moved[next] = new LayoutPoint(pts[next].X + d, pts[next].Y);
				var before = pts[far].X - pts[next].X;
				var after = pts[far].X - moved[next].X;
				if (Math.Sign(before) != Math.Sign(after) || Math.Abs(after) < 10)
					continue;
				if (ValidatePath(p, pts.ToList(), boxes, groups) is not null && ValidatePath(p, moved, boxes, groups) is null)
					continue;
				var clash = false;
				for (var k = 0; k + 1 < moved.Count && !clash; k++)
					clash = Clashes(p.Edge.Index, moved, k);
				if (!clash && CrossCount(p.Edge.Index, moved) <= CrossCount(p.Edge.Index, pts))
					polylines[p.Edge.Index] = moved;
			}
		}

		CentreStraight();
		Untangle();
		SlideRuns();
		RoomForLabels();
		FlattenEnds();
		SpreadLanes(true);
		SpreadLanes(false);
		OffTheBorders();

		// Ports on one side of a box are handed out before the lines are routed, so two lines can end up in the wrong order and
		// cross just outside it. Swapping their places (and the runs that start there) keeps the spacing and removes the crossing.
		void Untangle()
		{
			var sides = plans
				.Where(p => p.Fixed is null)
				.SelectMany(p => new[] { (Plan: p, AtEnd: false, Key: (p.S.Id, Side: p.SSide)), (Plan: p, AtEnd: true, Key: (p.T.Id, Side: p.TSide)) })
				.GroupBy(e => e.Key)
				.Where(g => g.Count() > 1)
				.OrderBy(g => g.Key.Id, StringComparer.Ordinal)
				.ThenBy(g => g.Key.Side)
				.Select(g => g.OrderBy(e => e.Plan.Edge.Index).ToList())
				.ToList();

			if (sides.Count == 0)
				return;

			// A rejected swap leaves all routes unchanged. Reuse their scores until a swap moves a line.
			var weights = new Dictionary<int, int>();

			int CurrentWeight(int index)
			{
				if (weights.TryGetValue(index, out var weight))
					return weight;
				weight = CrossWeight(index, polylines[index]);
				weights.Add(index, weight);
				return weight;
			}

			for (var pass = 0; pass < 3; pass++)
			{
				var changed = false;
				foreach (var side in sides)
				{
					for (var i = 0; i < side.Count; i++)
					{
						var first = side[i];
						for (var j = i + 1; j < side.Count; j++)
						{
							var second = side[j];
							var before = CurrentWeight(first.Plan.Edge.Index) + CurrentWeight(second.Plan.Edge.Index);
							if (before == 0 || !Swap(first.Plan, first.AtEnd, second.Plan, second.AtEnd, first.Key.Side is 1 or 3, before))
								continue;
							weights.Clear();
							changed = true;
						}
					}
				}

				if (!changed)
					break;
			}
		}

		bool Swap(Plan first, bool firstAtEnd, Plan second, bool secondAtEnd, bool alongX, int before)
		{
			if (ReferenceEquals(first, second))
				return false;
			var one = polylines[first.Edge.Index];
			var two = polylines[second.Edge.Index];
			var newOne = WithPort(one, firstAtEnd, PortOf(two, secondAtEnd, alongX), alongX);
			var newTwo = WithPort(two, secondAtEnd, PortOf(one, firstAtEnd, alongX), alongX);
			if (newOne is null || newTwo is null)
				return false;

			polylines[first.Edge.Index] = newOne;
			polylines[second.Edge.Index] = newTwo;
			// Each crossing adds weight, so stop as soon as the swap cannot improve the pair.
			var remaining = before - CrossWeight(first.Edge.Index, newOne, before);
			var improves = remaining > 0 && CrossWeight(second.Edge.Index, newTwo, remaining) < remaining;
			var keep = improves && Sound(first, one, newOne) && Sound(second, two, newTwo);
			if (!keep)
			{
				polylines[first.Edge.Index] = one;
				polylines[second.Edge.Index] = two;
			}

			return keep;
		}

		static double PortOf(List<LayoutPoint> pts, bool atEnd, bool alongX)
		{
			var tip = atEnd ? pts[^1] : pts[0];
			return alongX ? tip.X : tip.Y;
		}

		// the route with its port moved along the box's side: only a line that turns can take the move without a new corner
		static List<LayoutPoint>? WithPort(List<LayoutPoint> pts, bool atEnd, double port, bool alongX)
		{
			var n = pts.Count;
			if (n < 3)
				return null;
			var (tip, next, far) = atEnd ? (n - 1, n - 2, n - 3) : (0, 1, 2);
			if (alongX ? Math.Abs(pts[tip].X - pts[next].X) >= 0.5 : Math.Abs(pts[tip].Y - pts[next].Y) >= 0.5)
				return null;
			var moved = pts.ToList();
			moved[tip] = alongX ? new LayoutPoint(port, pts[tip].Y) : new LayoutPoint(pts[tip].X, port);
			moved[next] = alongX ? new LayoutPoint(port, pts[next].Y) : new LayoutPoint(pts[next].X, port);
			var run = Math.Abs(alongX ? moved[far].X - port : moved[far].Y - port);
			return run is >= 0.5 and < TinyJog ? null : moved;
		}

		// A middle run can often cross fewer lines a little higher or lower (left or right): try it just beyond each run it crosses.
		void SlideRuns()
		{
			foreach (var p in plans.Where(p => p.Fixed is null).OrderBy(p => p.Edge.Index))
			{
				var index = p.Edge.Index;
				for (var k = 1; k + 2 < polylines[index].Count; k++)
				{
					var pts = polylines[index];
					var best = CrossWeight(index, pts);
					if (best == 0)
						break;
					var horizontal = Horizontal(pts[k], pts[k + 1]);
					foreach (var at in BeyondCrossed(index, pts, horizontal))
					{
						var moved = pts.ToList();
						moved[k] = horizontal ? new LayoutPoint(pts[k].X, at) : new LayoutPoint(at, pts[k].Y);
						moved[k + 1] = horizontal ? new LayoutPoint(pts[k + 1].X, at) : new LayoutPoint(at, pts[k + 1].Y);
						if (!KeepsShape(pts, moved, k - 1) || !KeepsShape(pts, moved, k + 1))
							continue;
						var count = CrossWeight(index, moved, best);
						if (count >= best || !Sound(p, pts, moved))
							continue;
						best = count;
						polylines[index] = moved;
					}
				}
			}
		}

		// positions 12px before and after the ends of every run of another line that this route crosses
		IEnumerable<double> BeyondCrossed(int owner, List<LayoutPoint> route, bool horizontal)
		{
			var at = new SortedSet<double>();
			foreach (var (other, opts) in polylines)
			{
				if (other == owner)
					continue;
				for (var j = 0; j + 1 < opts.Count; j++)
				{
					var a = opts[j];
					var b = opts[j + 1];
					var crossed = false;
					for (var i = 0; i + 1 < route.Count && !crossed; i++)
						crossed = SegmentsCross(route[i], route[i + 1], a, b);
					if (!crossed)
						continue;
					for (var k = j; k <= j + 1; k++)
					{
						var end = opts[k];
						var c = horizontal ? end.Y : end.X;
						_ = at.Add(c - 12);
						_ = at.Add(c + 12);
					}
				}
			}

			return at;
		}

		// the run next to a moved one still heads the same way, and stays long enough to read
		bool KeepsShape(List<LayoutPoint> was, List<LayoutPoint> now, int k)
		{
			double dx = now[k + 1].X - now[k].X, dy = now[k + 1].Y - now[k].Y;
			if (Math.Sign(dx) != Math.Sign(was[k + 1].X - was[k].X) || Math.Sign(dy) != Math.Sign(was[k + 1].Y - was[k].Y))
				return false;
			var atEnd = k == 0 || k == now.Count - 2;
			return Math.Abs(dx) + Math.Abs(dy) >= (atEnd ? MinEnd : TinyJog);
		}

		// A label wants the middle of its line's longest run. When a neighbour runs too close for that, the run moves away by as much
		// as the label needs, so the label does not end up on a corner or against a box.
		void RoomForLabels()
		{
			foreach (var p in plans.Where(p => p.Fixed is null && p.Edge.LabelW > 0).OrderBy(p => p.Edge.Index))
			{
				var index = p.Edge.Index;
				var pts = polylines[index];
				var k = -1;
				var longest = 0.0;
				for (var i = 1; i + 2 < pts.Count; i++)
				{
					var length = Math.Abs(pts[i + 1].X - pts[i].X) + Math.Abs(pts[i + 1].Y - pts[i].Y);
					if (length > longest)
						(k, longest) = (i, length);
				}

				if (k < 0)
					continue;
				var upright = Vertical(pts[k], pts[k + 1]);
				var half = ((upright ? p.Edge.LabelW : p.Edge.LabelH) / 2) + 4;
				if (longest < (upright ? p.Edge.LabelH : p.Edge.LabelW) + 8 || LineUnderLabel(index, pts, k, p.Edge.LabelW, p.Edge.LabelH) is not { } other)
					continue;
				// beside the neighbour, a little further when that runs along a group border, or in line with the run next to it (no jog
				// left). The first and last runs stay: they are what leaves and enters a box square to its side
				var (before, after) = upright ? (pts[k - 1].X, pts[k + 2].X) : (pts[k - 1].Y, pts[k + 2].Y);
				foreach (var at in new[] { other + half, other - half, other + half + 5, other - half - 5, other + half + 9, other - half - 9, after, before })
				{
					var moved = pts.ToList();
					moved[k] = upright ? new LayoutPoint(at, pts[k].Y) : new LayoutPoint(pts[k].X, at);
					moved[k + 1] = upright ? new LayoutPoint(at, pts[k + 1].Y) : new LayoutPoint(pts[k + 1].X, at);
					if (
						!((k > 1 && Gone(moved, k - 1)) || KeepsShape(pts, moved, k - 1)) ||
						!((k + 2 < pts.Count - 1 && Gone(moved, k + 1)) || KeepsShape(pts, moved, k + 1)) ||
						LineUnderLabel(index, moved, k, p.Edge.LabelW, p.Edge.LabelH) is not null || CrossCount(index, moved) > CrossCount(index, pts)
					)
						continue;
					// a jog that vanished leaves a doubled point behind
					moved = moved.Where((q, i) => i == 0 || Math.Abs(q.X - moved[i - 1].X) + Math.Abs(q.Y - moved[i - 1].Y) >= 0.5).ToList();
					if (!Sound(p, pts, moved))
						continue;
					polylines[index] = moved;
					break;
				}

				if (LineUnderLabel(index, polylines[index], k, p.Edge.LabelW, p.Edge.LabelH) is { } still)
					PushNeighbour(index, upright ? pts[k].X : pts[k].Y, still, half, upright);
			}
		}

		// The labelled run has nowhere to go: the unlabelled line beside it steps back instead.
		void PushNeighbour(int owner, double run, double neighbour, double half, bool upright)
		{
			var to = run + (Math.Sign(neighbour - run) * (half + 2));
			foreach (var p in plans.Where(p => p.Fixed is null && p.Edge.LabelW <= 0 && p.Edge.Index != owner).OrderBy(p => p.Edge.Index))
			{
				var pts = polylines[p.Edge.Index];
				for (var k = 1; k + 2 < pts.Count; k++)
				{
					var (a, b) = (pts[k], pts[k + 1]);
					if (Vertical(a, b) != upright || Math.Abs((upright ? a.X : a.Y) - neighbour) >= 0.5)
						continue;
					var moved = pts.ToList();
					moved[k] = upright ? new LayoutPoint(to, a.Y) : new LayoutPoint(a.X, to);
					moved[k + 1] = upright ? new LayoutPoint(to, b.Y) : new LayoutPoint(b.X, to);
					if (
						KeepsShape(pts, moved, k - 1) && KeepsShape(pts, moved, k + 1) && CrossCount(p.Edge.Index, moved) <= CrossCount(
							p.Edge.Index,
							pts
						) && Sound(p, pts, moved)
					)
						polylines[p.Edge.Index] = moved;
					return;
				}
			}
		}

		static bool Gone(List<LayoutPoint> pts, int k) => Math.Abs(pts[k + 1].X - pts[k].X) + Math.Abs(pts[k + 1].Y - pts[k].Y) < 0.5;

		// where the other line lies that a label at the middle of run k would cover: its x for an upright run, its y for a level one
		double? LineUnderLabel(int owner, List<LayoutPoint> route, int k, double width, double height)
		{
			var upright = Vertical(route[k], route[k + 1]);
			var (cx, cy) = ((route[k].X + route[k + 1].X) / 2, (route[k].Y + route[k + 1].Y) / 2);
			var (hw, hh) = ((width / 2) + 2, (height / 2) + 2);
			foreach (var (other, opts) in polylines)
			{
				if (other == owner)
					continue;
				for (var j = 0; j + 1 < opts.Count; j++)
				{
					var (a, b) = (opts[j], opts[j + 1]);
					if (Vertical(a, b) != upright)
						continue;
					if (Math.Max(a.X, b.X) > cx - hw && Math.Min(a.X, b.X) < cx + hw && Math.Max(a.Y, b.Y) > cy - hh && Math.Min(a.Y, b.Y) < cy + hh)
						return upright ? a.X : a.Y;
				}
			}

			return null;
		}

		// Lines that share the gap between two columns (or rows) of boxes stand evenly in it. Where some are bunched they spread
		// out, keeping their order, so that none crosses another it did not already cross.
		void SpreadLanes(bool upright)
		{
			const double comfortable = 16, widest = 24;
			var columns = new List<(double Lo, double Hi)>();
			foreach (var (lo, hi) in boxes.Select(b => upright ? (b.X, b.Right) : (b.Y, b.Bottom)).OrderBy(b => b.Item1))
			{
				if (columns.Count > 0 && lo <= columns[^1].Hi)
					columns[^1] = (columns[^1].Lo, Math.Max(columns[^1].Hi, hi));
				else
					columns.Add((lo, hi));
			}

			for (var c = 0; c + 1 < columns.Count; c++)
			{
				var (from, to) = (columns[c].Hi + MinEnd, columns[c + 1].Lo - MinEnd);
				var runs = new List<(Plan Plan, int Run, double At)>();
				foreach (var p in plans.Where(p => p.Fixed is null).OrderBy(p => p.Edge.Index))
				{
					var pts = polylines[p.Edge.Index];
					for (var k = 1; k + 2 < pts.Count; k++)
					{
						if (Vertical(pts[k], pts[k + 1]) != upright)
							continue;
						var at = upright ? pts[k].X : pts[k].Y;
						if (at > columns[c].Hi && at < columns[c + 1].Lo)
							runs.Add((p, k, at));
					}
				}

				var lanes = runs.Select(r => Math.Round(r.At)).Distinct().OrderBy(a => a).ToList();
				if (lanes.Count < 2 || to - from < lanes.Count)
					continue;
				var tightest = Enumerable.Range(1, lanes.Count - 1).Min(i => lanes[i] - lanes[i - 1]);
				var pitch = Math.Min(widest, (to - from) / (lanes.Count - 1));
				if (tightest >= comfortable || pitch <= tightest + 1)
					continue;
				var first = ((from + to) / 2) - (pitch * (lanes.Count - 1) / 2);

				var before = runs.Select(r => r.Plan.Edge.Index).Distinct().ToDictionary(i => i, i => polylines[i]);
				var crossed = before.Keys.Sum(i => CrossCount(i, polylines[i]));
				var covered = CoveredLabels();
				foreach (var (plan, k, at) in runs)
				{
					var target = first + (pitch * lanes.IndexOf(Math.Round(at)));
					var moved = polylines[plan.Edge.Index].ToList();
					moved[k] = upright ? new LayoutPoint(target, moved[k].Y) : new LayoutPoint(moved[k].X, target);
					moved[k + 1] = upright ? new LayoutPoint(target, moved[k + 1].Y) : new LayoutPoint(moved[k + 1].X, target);
					polylines[plan.Edge.Index] = moved;
				}

				var fine = before.Keys.Sum(i => CrossCount(i, polylines[i])) <= crossed && CoveredLabels().IsSubsetOf(covered) && runs.All(
					r => Sound(r.Plan, before[r.Plan.Edge.Index], polylines[r.Plan.Edge.Index])
				);
				if (fine)
					continue;
				foreach (var (i, pts) in before)
					polylines[i] = pts;
			}
		}

		// labels that would end up with another line through them, placed as they will be drawn
		HashSet<int> CoveredLabels()
		{
			var segs = polylines
				.Values
				.SelectMany(pts => Enumerable.Range(0, pts.Count - 1).Select(i => new Seg(pts[i].X, pts[i].Y, pts[i + 1].X, pts[i + 1].Y)))
				.ToList();
			var placed = new List<(double X0, double Y0, double X1, double Y1)>();
			var covered = new HashSet<int>();
			foreach (var p in plans.Where(p => p.Edge.LabelW > 0))
			{
				var pts = polylines[p.Edge.Index];
				if (PlaceLabel(pts, p.Edge, boxes, groups, placed, segs, p.Fixed is not null ? p.Edge.HintLabel : null) is not { } at)
					continue;
				// a line that only grazes the edge of the pill does not count
				var (hw, hh) = ((p.Edge.LabelW / 2) - 3, (p.Edge.LabelH / 2) - 3);
				var struck = polylines.Any(
					other => other.Key != p.Edge.Index && Enumerable.Range(0, other.Value.Count - 1).Any(
						i => Math.Max(other.Value[i].X, other.Value[i + 1].X) > at.X - hw && Math.Min(other.Value[i].X, other.Value[i + 1].X) < at.X +
							hw && Math.Max(other.Value[i].Y, other.Value[i + 1].Y) > at.Y - hh && Math.Min(other.Value[i].Y, other.Value[i + 1].Y) < at.Y + hh
					)
				);
				if (struck)
					_ = covered.Add(p.Edge.Index);
			}

			return covered;
		}

		// A run lying along a group's border reads as part of the frame: it moves clear, inwards or outwards.
		void OffTheBorders()
		{
			const double clear = 9;
			foreach (var p in plans.Where(p => p.Fixed is null).OrderBy(p => p.Edge.Index))
			{
				var index = p.Edge.Index;
				for (var k = 1; k + 2 < polylines[index].Count; k++)
				{
					var pts = polylines[index];
					var level = Horizontal(pts[k], pts[k + 1]);
					var at = level ? pts[k].Y : pts[k].X;
					var (lo, hi) = level
						? (Math.Min(pts[k].X, pts[k + 1].X), Math.Max(pts[k].X, pts[k + 1].X))
						: (Math.Min(pts[k].Y, pts[k + 1].Y), Math.Max(pts[k].Y, pts[k + 1].Y));
					var borders = groups
						.Where(g => Math.Min(hi, level ? g.X + g.W : g.Y + g.H) - Math.Max(lo, level ? g.X : g.Y) > 20)
						.SelectMany(g => level ? new[] { g.Y, g.Y + g.H } : [g.X, g.X + g.W])
						.Where(b => Math.Abs(b - at) < clear - 1)
						.ToList();
					if (borders.Count == 0)
						continue;
					foreach (var to in new[] { borders[0] - clear, borders[0] + clear })
					{
						var moved = pts.ToList();
						moved[k] = level ? new LayoutPoint(pts[k].X, to) : new LayoutPoint(to, pts[k].Y);
						moved[k + 1] = level ? new LayoutPoint(pts[k + 1].X, to) : new LayoutPoint(to, pts[k + 1].Y);
						if (
							!KeepsShape(pts, moved, k - 1) || !KeepsShape(pts, moved, k + 1) || ShortEndShortfall(moved) > ShortEndShortfall(pts) || CrossCount(
								index,
								moved
							) > CrossCount(index, pts) || !Sound(p, pts, moved)
						)
							continue;
						polylines[index] = moved;
						break;
					}
				}
			}
		}

		// A jog next to a box that only brings the line to its slot is not worth two turns: the port moves to the run instead, as long
		// as it stays well inside the side and clear of the other ports there.
		void FlattenEnds()
		{
			foreach (var p in plans.Where(p => p.Fixed is null && p.Edge.LabelW <= 0).OrderBy(p => p.Edge.Index))
			{
				foreach (var atEnd in new[] { true, false })
				{
					var original = polylines[p.Edge.Index];
					var box = atEnd ? p.T : p.S;
					var side = atEnd ? p.TSide : p.SSide;
					if (box.Outline != PortOutline.Rectangle || box.Id.StartsWith('\u0002'))
						continue;
					var work = atEnd ? original.ToList() : Enumerable.Reverse(original).ToList();
					var n = work.Count;
					if (n < 4)
						continue;
					LayoutPoint tip = work[n - 1], c = work[n - 2], b = work[n - 3], a = work[n - 4];
					var alongX = side is 1 or 3;
					var shaped = alongX ? Vertical(tip, c) && Horizontal(c, b) && Vertical(b, a) : Horizontal(tip, c) && Vertical(c, b) && Horizontal(b, a);
					if (!shaped)
						continue;
					var port = alongX ? b.X : b.Y;
					var (lo, hi) = alongX ? (box.X, box.Right) : (box.Y, box.Bottom);
					if (Math.Abs(port - (alongX ? tip.X : tip.Y)) > PortSlide || port < lo + 10 || port > hi - 10)
						continue;
					var taken = plans.Where(q => !ReferenceEquals(q, p)).Any(q =>
					{
						var other = polylines[q.Edge.Index];
						return (q.S.Id == box.Id && q.SSide == side && Math.Abs((alongX ? other[0].X : other[0].Y) - port) < 16) ||
							(q.T.Id == box.Id && q.TSide == side && Math.Abs((alongX ? other[^1].X : other[^1].Y) - port) < 16);
					});
					if (taken)
						continue;
					var moved = work.Take(n - 3).ToList();
					moved.Add(alongX ? new LayoutPoint(port, tip.Y) : new LayoutPoint(tip.X, port));
					if (Math.Abs(moved[^1].X - a.X) + Math.Abs(moved[^1].Y - a.Y) < MinEnd)
						continue;
					var forward = atEnd ? moved : Enumerable.Reverse(moved).ToList();
					if (CrossWeight(p.Edge.Index, forward) > CrossWeight(p.Edge.Index, original))
						continue;
					polylines[p.Edge.Index] = forward;
					if (!Sound(p, original, forward))
						polylines[p.Edge.Index] = original;
				}
			}
		}

		// A straight line that has both its sides to itself (another line moved to the side of the box) runs from middle to middle.
		void CentreStraight()
		{
			foreach (var p in plans.Where(p => p.Fixed is null).OrderBy(p => p.Edge.Index))
			{
				var pts = polylines[p.Edge.Index];
				var alongX = p.SSide is 1 or 3;
				if (pts.Count < 2 || (alongX ? p.TSide is not (1 or 3) : p.TSide is not (0 or 2)) || p.S.Id.StartsWith('\u0002') || p.T.Id.StartsWith('\u0002'))
					continue;
				var at = alongX ? pts[0].X : pts[0].Y;
				if (pts.Any(q => Math.Abs((alongX ? q.X : q.Y) - at) >= 0.5))
					continue;
				if (
					plans.Count(q => (q.S.Id == p.S.Id && q.SSide == p.SSide) || (q.T.Id == p.S.Id && q.TSide == p.SSide)) != 1 || plans.Count(
						q => (q.S.Id == p.T.Id && q.SSide == p.TSide) || (q.T.Id == p.T.Id && q.TSide == p.TSide)
					) != 1
				)
					continue;
				var source = alongX ? p.S.Cx : p.S.Cy;
				var target = alongX ? p.T.Cx : p.T.Cy;
				foreach (var centre in new[] { (source + target) / 2, source, target })
				{
					if (
						!(alongX
							? Within(centre, p.S.X, p.S.Right) && Within(centre, p.T.X, p.T.Right)
							: Within(centre, p.S.Y, p.S.Bottom) && Within(centre, p.T.Y, p.T.Bottom))
					)
						continue;
					var moved = pts.Select(q => alongX ? new LayoutPoint(centre, q.Y) : new LayoutPoint(q.X, centre)).ToList();
					if (CrossCount(p.Edge.Index, moved) > CrossCount(p.Edge.Index, pts))
						continue;
					polylines[p.Edge.Index] = moved;
					if (Sound(p, pts, moved))
						break;
					polylines[p.Edge.Index] = pts;
				}
			}
		}

		// crossings, a little worse for each one close to a box the line leaves or reaches
		int CrossWeight(int owner, List<LayoutPoint> route, int stopAt = int.MaxValue)
		{
			var weight = 0;
			foreach (var (other, opts) in polylines)
			{
				if (other == owner)
					continue;
				for (var j = 0; j + 1 < opts.Count; j++)
				{
					var a = opts[j];
					var b = opts[j + 1];
					for (var i = 0; i + 1 < route.Count; i++)
					{
						var start = route[i];
						var end = route[i + 1];
						if (!SegmentsCross(start, end, a, b))
							continue;
						var horizontal = Horizontal(start, end);
						var x = horizontal ? a.X : start.X;
						var y = horizontal ? start.Y : a.Y;
						var near = Near(route[0], x, y) || Near(route[^1], x, y);
						weight += near ? 11 : 10;
						if (weight >= stopAt)
							return weight;
					}
				}
			}

			return weight;

			static bool Near(LayoutPoint end, double x, double y) => Math.Abs(end.X - x) + Math.Abs(end.Y - y) < 80;
		}

		bool Sound(Plan p, List<LayoutPoint> was, List<LayoutPoint> now)
		{
			if (ValidatePath(p, was.ToList(), boxes, groups) is not null && ValidatePath(p, now.ToList(), boxes, groups) is null)
				return false;
			for (var k = 0; k + 1 < now.Count; k++)
			{
				if (Clashes(p.Edge.Index, now, k))
					return false;
			}

			return true;
		}
	}

	// An edge written against a subgraph attaches to the subgraph's border rather than to the inner node it was mapped to.
	// (An edge between a subgraph and one of its own members keeps the inner node: there is no border to cross.)
	private static Box GroupEnd(Box node, string? groupId, string otherEnd, IReadOnlyList<GroupBox> groups)
	{
		if (groupId is null)
			return node;
		var g = groups.FirstOrDefault(x => x.Id == groupId);
		return g is null || g.NodeIds.Contains(otherEnd) ? node : new Box("\u0002" + groupId, g.X, g.Y, g.W, g.H, PortOutline.Rectangle, node.Id);
	}

	private static (int SSide, int TSide) ChooseSides(Box s, Box t, bool vertical, IReadOnlyList<Box> boxes, bool acrossGroups)
	{
		// A back edge (target above source in a top-down flow) goes straight up when the way is free. When it is not:
		//  - into a group the source is not in, it leaves through the top of the source and enters through the bottom of the
		//    target, as mermaid.js does, and the search threads the run between the boxes: a side entry would cut through the
		//    group's wall and pile arrowheads onto its sides;
		//  - otherwise it leaves and enters through the side facing the nearer outside edge, so it never shares ports with the
		//    forward edges and takes the fewest bends (mermaid.js loops round the outside there too).
		if (vertical && t.Cy < s.Cy - 1)
		{
			var lo = Math.Max(s.X, t.X);
			var hi = Math.Min(s.Right, t.Right);
			var blocked = hi - lo < 10 || boxes.Any(b => b.Id != s.MemberId && b.Id != t.MemberId && b.Cy > t.Cy && b.Cy < s.Cy && b.Right > lo && b.X < hi);
			if (blocked)
			{
				if (acrossGroups)
					return (3, 1);
				var mid = (boxes.Min(b => b.X) + boxes.Max(b => b.Right)) / 2;
				var side = (s.Cx + t.Cx) / 2 >= mid ? 0 : 2;
				return (side, side);
			}
		}

		var dx = t.Cx - s.Cx;
		var dy = t.Cy - s.Cy;
		var gapY = Math.Max(t.Y - s.Bottom, s.Y - t.Bottom);
		var gapX = Math.Max(t.X - s.Right, s.X - t.Right);
		var useVertical = vertical ? gapY >= 0 || gapX < 0 : gapX < 0 && gapY >= 0;
		return useVertical ? (dy >= 0 ? 1 : 3, dy >= 0 ? 3 : 1) : (dx >= 0 ? 0 : 2, dx >= 0 ? 2 : 0);
	}

	// Several arrows into a tiny node (an end state) would pile onto a few pixels: the outer ones come in from the sides instead.
	private static void AngleIntoSmallTargets(List<Plan> plans)
	{
		foreach (var grp in plans.Where(p => p.T.W < 40 && p.T.H < 40 && p.TSide == 3 && p.SSide == 1).GroupBy(p => p.T.Id))
		{
			var list = grp.OrderBy(p => p.S.Cx).ToList();
			if (list.Count < 2)
				continue;
			var first = list[0];
			var last = list[^1];
			if (first.S.Cx < first.T.Cx - 4)
			{
				first.TSide = 2;
				first.NoHint = true;
			}

			if (last.S.Cx > last.T.Cx + 4)
			{
				last.TSide = 0;
				last.NoHint = true;
			}
		}
	}

	// Ports sit where the edge can run straight: at the middle of the stretch where both boxes overlap along the side's axis
	// (else at the other end's centre), clamped to the usable part of the side and kept 14px apart.
	private static void AssignPorts(List<Plan> plans, IReadOnlyList<GroupBox> subgraphs, IReadOnlyList<Box> allBoxes)
	{
		var groups = new Dictionary<(string, int), List<(Plan Plan, bool IsSource, double Key)>>();
		var boxes = new Dictionary<string, Box>(StringComparer.Ordinal);
		var sideLoad = new Dictionary<(string, int), int>();
		foreach (var p in plans)
		{
			sideLoad[(p.S.Id, p.SSide)] = sideLoad.GetValueOrDefault((p.S.Id, p.SSide)) + 1;
			sideLoad[(p.T.Id, p.TSide)] = sideLoad.GetValueOrDefault((p.T.Id, p.TSide)) + 1;
		}

		void Add(Box b, int side, Plan p, bool src, Box other)
		{
			boxes[b.Id] = b;
			var alongX = side is 1 or 3;
			var (lo, hi) = Usable(b, alongX);
			var (olo, ohi) = Usable(other, alongX);
			var from = Math.Max(lo, olo);
			var to = Math.Min(hi, ohi);
			// Boxes that do not face each other: a side with several edges spreads them towards where each one comes from, so
			// they do not cross; a side with one edge attaches at its middle.
			var key = from <= to ? (from + to) / 2 : sideLoad[(b.Id, side)] == 1 ? (alongX ? b.Cx : b.Cy) : alongX ? other.Cx : other.Cy;
			// An arrow that arrives side-on, or loops back, attaches at the middle of its side; so does an arrow to a
			// subgraph box (it points at the box as a whole, not at wherever the other end happens to be).
			var facing = (p.SSide + 2) % 4 == p.TSide;
			if (!facing || b.Id.StartsWith('\u0002'))
				key = alongX ? b.Cx : b.Cy;
			if (side == 3)
				key = BesideTitle(b, other, key, subgraphs, allBoxes);
			if (!groups.TryGetValue((b.Id, side), out var l))
				groups[(b.Id, side)] = l = [];
			l.Add((p, src, key));
		}

		foreach (var p in plans)
		{
			Add(p.S, p.SSide, p, true, p.T);
			Add(p.T, p.TSide, p, false, p.S);
		}

		foreach (var ((id, side), list) in groups)
		{
			var b = boxes[id];
			var alongX = side is 1 or 3;
			var (lo, hi) = Usable(b, alongX);
			var sorted = list.OrderBy(i => i.Key).ThenBy(i => i.Plan.Edge.Index).ToList();
			var pos = sorted.Select(i => b.Outline == PortOutline.Centre ? (lo + hi) / 2 : Math.Clamp(i.Key, lo, hi)).ToArray();
			if (b.Outline != PortOutline.Centre)
			{
				// The ports on a side sit at equal spacing, border | gap | port | gap | port | gap | border, in the order of where
				// their edges go (so they do not cross): one port is in the middle, two at a third and two thirds, and so on.
				var start = alongX ? b.X : b.Y;
				var length = alongX ? b.W : b.H;
				for (var k = 0; k < pos.Length; k++)
					pos[k] = Math.Clamp(start + (length * (k + 1) / (pos.Length + 1)), lo, hi);
				// a labelled edge's pill sits on its run, so the ports next to it keep clear of the pill; narrow sides still
				// keep the arrowheads apart
				var pill = sorted.Max(i => i.Plan.Edge.LabelW);
				Separate(pos, lo, hi, pill > 0 ? Math.Clamp((pill / 2) + 8, 14, Math.Max(14, (hi - lo) / Math.Max(1, pos.Length - 1))) : 14);
			}

			var origin = alongX ? b.X : b.Y;
			var size = alongX ? b.W : b.H;
			for (var i = 0; i < sorted.Count; i++)
			{
				var pt = PortOn(b, side, (pos[i] - origin) / size);
				if (sorted[i].IsSource)
					sorted[i].Plan.SPort = pt;
				else
					sorted[i].Plan.TPort = pt;
			}
		}
	}

	// A port on the top of a node in the first row of a subgraph, for an edge coming from outside that subgraph, runs
	// straight up through the subgraph's header: keep it clear of the title text when the side is wide enough.
	private static double BesideTitle(Box b, Box other, double key, IReadOnlyList<GroupBox> subgraphs, IReadOnlyList<Box> allBoxes)
	{
		if (b.Id.StartsWith('\u0002'))
			return key;
		var (lo, hi) = Usable(b, true);
		foreach (var g in subgraphs)
		{
			if (g.LabelW <= 0 || !g.NodeIds.Contains(b.MemberId) || g.NodeIds.Contains(other.MemberId))
				continue;
			// (a title at the right end is left to the router, which treats it as an obstacle)
			var titleEnd = g.X + g.LabelW + Margin;
			if (g.TitleAtEnd || key >= titleEnd || key < g.X || titleEnd > hi)
				continue;
			// only the top row: anything of the subgraph above this node would sit between the port and the header
			if (allBoxes.Any(o => o.Id != b.Id && g.NodeIds.Contains(o.Id) && o.Bottom <= b.Y && o.Right > titleEnd - g.LabelW && o.X < titleEnd))
				continue;
			key = Math.Max(titleEnd, lo);
		}

		return key;
	}

	private static (double Lo, double Hi) Usable(Box b, bool alongX)
	{
		var origin = alongX ? b.X : b.Y;
		var size = alongX ? b.W : b.H;
		var margin = b.Outline is PortOutline.Diamond or PortOutline.Ellipse ? size * 0.22 : Math.Min(10, size / 4);
		return (origin + margin, origin + size - margin);
	}

	private static void Separate(double[] pos, double lo, double hi, double gap)
	{
		if (pos.Length > 1 && (hi - lo) < gap * (pos.Length - 1))
		{
			for (var i = 0; i < pos.Length; i++)
				pos[i] = lo + ((hi - lo) * i / (pos.Length - 1));
			return;
		}

		for (var i = 1; i < pos.Length; i++)
			pos[i] = Math.Max(pos[i], pos[i - 1] + gap);
		for (var i = pos.Length - 2; i >= 0; i--)
		{
			if (pos[^1] > hi)
				pos[i] = Math.Min(pos[i], pos[i + 1] - gap);
		}

		if (pos.Length > 0 && pos[^1] > hi)
		{
			pos[^1] = hi;
			for (var i = pos.Length - 2; i >= 0; i--)
				pos[i] = Math.Min(pos[i], pos[i + 1] - gap);
		}
	}

	// Facing ports closer than two stubs apart share the gap instead of overshooting each other.
	private static void ShrinkStubs(Plan p)
	{
		var facing = (p.SSide + 2) % 4 == p.TSide;
		if (!facing)
			return;
		var d = p.SSide is 1 or 3 ? Math.Abs(p.TPort.Y - p.SPort.Y) : Math.Abs(p.TPort.X - p.SPort.X);
		if (d >= (2 * Stub) + 2)
			return;
		var half = Math.Max(4, Math.Floor(d / 2 * 2) / 2);
		p.SStub = half;
		p.TStub = Math.Max(4, d - half);
		if (p.SStub + p.TStub > d)
			p.TStub = d - p.SStub;
	}

	// Port at fraction f along a bounding-box side, pulled onto the node outline for diamonds and ellipses.
	private static LayoutPoint PortOn(Box b, int side, double f)
	{
		var x = side is 1 or 3 ? b.X + (b.W * f) : (side == 0 ? b.Right : b.X);
		var y = side is 0 or 2 ? b.Y + (b.H * f) : (side == 1 ? b.Bottom : b.Y);
		if (b.Outline is PortOutline.Diamond or PortOutline.Ellipse)
		{
			if (side is 1 or 3)
			{
				var t = Math.Min(1, Math.Abs(x - b.Cx) / (b.W / 2));
				var depth = b.Outline == PortOutline.Diamond ? 1 - t : Math.Sqrt(Math.Max(0, 1 - (t * t)));
				y = side == 1 ? b.Cy + (b.H / 2 * depth) : b.Cy - (b.H / 2 * depth);
			}
			else
			{
				var t = Math.Min(1, Math.Abs(y - b.Cy) / (b.H / 2));
				var depth = b.Outline == PortOutline.Diamond ? 1 - t : Math.Sqrt(Math.Max(0, 1 - (t * t)));
				x = side == 0 ? b.Cx + (b.W / 2 * depth) : b.Cx - (b.W / 2 * depth);
			}
		}
		return new LayoutPoint(Round(x), Round(y));
	}

	private static double Round(double v) => Math.Round(v * 2) / 2;

	private static LayoutPoint Out(LayoutPoint p, int side, double d) => new(p.X + (Dx[side] * d), p.Y + (Dy[side] * d));

	private static LayoutEdgeResult SelfLoop(RouteEdge e, Box b)
	{
		var q = Math.Min(b.H / 4, 12);
		var x = b.Right + 28;
		var pts = new List<LayoutPoint> { new(b.Right, b.Cy - q), new(x, b.Cy - q), new(x, b.Cy + q), new(b.Right, b.Cy + q), };
		var label = e.LabelW > 0 ? new LayoutPoint(x + (e.LabelW / 2) + 4, b.Cy) : (LayoutPoint?)null;
		return new LayoutEdgeResult(e.Index, pts, label);
	}

	private static List<LayoutPoint> Fallback(Plan p)
	{
		var a = Out(p.SPort, p.SSide, p.SStub);
		var b = Out(p.TPort, p.TSide, p.TStub);
		var pts = new List<LayoutPoint> { p.SPort, a };
		if (p.SSide is 1 or 3)
		{
			var my = (a.Y + b.Y) / 2;
			pts.Add(new LayoutPoint(a.X, my));
			pts.Add(new LayoutPoint(b.X, my));
		}
		else
		{
			var mx = (a.X + b.X) / 2;
			pts.Add(new LayoutPoint(mx, a.Y));
			pts.Add(new LayoutPoint(mx, b.Y));
		}
		pts.Add(b);
		pts.Add(p.TPort);
		return pts;
	}

	// a port moved off its slot still reads as arriving at the box, not at its corner
	// (a kink too small to read as a turn is removed even when that brings the port close to the corner)
	private static bool Within(double at, double lo, double hi, double jog = double.MaxValue)
	{
		var inset = jog < TinyJog ? 8 : Math.Max(8, (hi - lo) * 0.15);
		return at >= lo + inset && at <= hi - inset;
	}

	// A short sideways jog between two parallel runs (ports a few px apart) becomes one straight line when the
	// other node's side can take the port at the same coordinate.
	private static List<LayoutPoint> Straighten(List<LayoutPoint> pts, Plan p, List<Plan> plans, IReadOnlyList<GroupBox> groups)
	{
		if (pts.Count != 4)
			return pts;
		var vertical = Math.Abs(pts[0].X - pts[1].X) < 0.01 && Math.Abs(pts[2].X - pts[3].X) < 0.01 && Math.Abs(pts[1].Y - pts[2].Y) < 0.01;
		var horizontal = Math.Abs(pts[0].Y - pts[1].Y) < 0.01 && Math.Abs(pts[2].Y - pts[3].Y) < 0.01 && Math.Abs(pts[1].X - pts[2].X) < 0.01;
		if (!vertical && !horizontal)
			return pts;
		var jog = vertical ? Math.Abs(pts[0].X - pts[3].X) : Math.Abs(pts[0].Y - pts[3].Y);
		// ports sit at their slots on the side: only a jog small enough to read as a kink is worth moving a port for
		// (a labelled edge keeps the narrow limit: its pill needs room beside the neighbours that a straighter line takes away)
		if (jog is < 0.5 || jog > (p.Edge.LabelW > 0 ? MaxPortShift : StraightenJog))
			return pts;
		// the target's port moves onto the source's line; failing that, the source's port moves onto the target's line
		if (vertical)
		{
			var x = pts[0].X;
			if (Within(x, p.T.X, p.T.Right, jog) && !PortTaken(plans, p, p.T, p.TSide, x, pts[3].Y) && !UnderTitle(p.T, p.TSide, x, p.S, groups))
				return [pts[0], new LayoutPoint(x, pts[1].Y), new LayoutPoint(x, pts[2].Y), new LayoutPoint(x, pts[3].Y)];
			x = pts[3].X;
			if (
				p.Fixed is null && p.S.Outline == PortOutline.Rectangle && Within(x, p.S.X, p.S.Right, jog) &&
				!PortTaken(plans, p, p.S, p.SSide, x, pts[0].Y) && !UnderTitle(p.S, p.SSide, x, p.T, groups)
			)
				return [new LayoutPoint(x, pts[0].Y), new LayoutPoint(x, pts[1].Y), new LayoutPoint(x, pts[2].Y), pts[3]];
			// neither port can move the whole way without crowding its neighbour: each gives half
			var mx = (pts[0].X + pts[3].X) / 2;
			if (
				p.Fixed is null && p.S.Outline == PortOutline.Rectangle && Within(mx, p.S.X, p.S.Right, jog) && Within(mx, p.T.X, p.T.Right, jog) &&
				!PortTaken(plans, p, p.S, p.SSide, mx, pts[0].Y) && !PortTaken(plans, p, p.T, p.TSide, mx, pts[3].Y) &&
				!UnderTitle(p.S, p.SSide, mx, p.T, groups) && !UnderTitle(p.T, p.TSide, mx, p.S, groups)
			)
				return [new LayoutPoint(mx, pts[0].Y), new LayoutPoint(mx, pts[1].Y), new LayoutPoint(mx, pts[2].Y), new LayoutPoint(mx, pts[3].Y)];
			return pts;
		}

		var y = pts[0].Y;
		if (Within(y, p.T.Y, p.T.Bottom, jog) && !PortTaken(plans, p, p.T, p.TSide, pts[3].X, y))
			return [pts[0], new LayoutPoint(pts[1].X, y), new LayoutPoint(pts[2].X, y), new LayoutPoint(pts[3].X, y)];
		y = pts[3].Y;
		if (p.Fixed is null && p.S.Outline == PortOutline.Rectangle && Within(y, p.S.Y, p.S.Bottom, jog) && !PortTaken(plans, p, p.S, p.SSide, pts[0].X, y))
			return [new LayoutPoint(pts[0].X, y), new LayoutPoint(pts[1].X, y), new LayoutPoint(pts[2].X, y), pts[3]];
		var my = (pts[0].Y + pts[3].Y) / 2;
		if (
			p.Fixed is null && p.S.Outline == PortOutline.Rectangle && my >= p.S.Y + 8 && my <= p.S.Bottom - 8 && my >= p.T.Y + 8 && my <= p.T.Bottom - 8 &&
			!PortTaken(plans, p, p.S, p.SSide, pts[0].X, my) && !PortTaken(plans, p, p.T, p.TSide, pts[3].X, my)
		)
			return [new LayoutPoint(pts[0].X, my), new LayoutPoint(pts[1].X, my), new LayoutPoint(pts[2].X, my), new LayoutPoint(pts[3].X, my)];
		return pts;
	}

	private static bool Near(LayoutPoint a, LayoutPoint b) => Math.Abs(a.X - b.X) <= MaxPortShift && Math.Abs(a.Y - b.Y) <= MaxPortShift;

	// The layout's own route (ports aligned to label columns, uniform jogs) is used when nothing is in its way.
	private static List<LayoutPoint>? AcceptHint(Plan p, IReadOnlyList<Box> boxes, IReadOnlyList<GroupBox> groups) =>
#pragma warning disable IDE0370
		ValidatePath(p, Simplify(p.Edge.Hint!.ToList()), boxes, groups);
#pragma warning restore IDE0370

	private static bool RidesBorder(GroupBox g, double x0, double y0, double x1, double y1)
	{
		const double Rail = 4;
		if (x1 - x0 < 0.5)
			return (Math.Abs(x0 - g.X) < Rail || Math.Abs(x0 - (g.X + g.W)) < Rail) && Math.Min(y1, g.Y + g.H) - Math.Max(y0, g.Y) > 2;
		if (y1 - y0 < 0.5)
			return (Math.Abs(y0 - g.Y) < Rail || Math.Abs(y0 - (g.Y + g.H)) < Rail) && Math.Min(x1, g.X + g.W) - Math.Max(x0, g.X) > 2;
		return false;
	}

	private static List<LayoutPoint>? ValidatePath(Plan p, List<LayoutPoint> pts, IReadOnlyList<Box> boxes, IReadOnlyList<GroupBox> groups)
	{
		if (pts.Count < 2)
			return null;

		static bool On(Box b, LayoutPoint q) => q.X >= b.X - 1 && q.X <= b.Right + 1 && q.Y >= b.Y - 1 && q.Y <= b.Bottom + 1;

		if (!On(p.S, pts[0]) || !On(p.T, pts[^1]))
			return null;

		var sId = p.S.MemberId;
		var tId = p.T.MemberId;
		for (var i = 0; i < pts.Count - 1; i++)
		{
			var x0 = Math.Min(pts[i].X, pts[i + 1].X);
			var x1 = Math.Max(pts[i].X, pts[i + 1].X);
			var y0 = Math.Min(pts[i].Y, pts[i + 1].Y);
			var y1 = Math.Max(pts[i].Y, pts[i + 1].Y);
			foreach (var b in boxes)
			{
				var inset = b.Id == sId || b.Id == tId ? 2 : -1;
				if (x1 > b.X + inset && x0 < b.Right - inset && y1 > b.Y + inset && y0 < b.Bottom - inset)
					return null;
			}

			var mx = (x0 + x1) / 2;
			var my = (y0 + y1) / 2;
			foreach (var g in groups)
			{
				var hasS = g.NodeIds.Contains(sId);
				var hasT = g.NodeIds.Contains(tId);
				if (!hasS && !hasT && mx > g.X && mx < g.X + g.W && my > g.Y && my < g.Y + g.H)
					return null;
				if (g.LabelW > 0 && x1 > g.TitleX + 2 && x0 < g.TitleX + g.LabelW && y1 > g.Y + 2 && y0 < g.Y + 28)
					return null;
				// a run that rides a border of a group it has nothing to do with reads as part of that group
				if (!hasS && !hasT && RidesBorder(g, x0, y0, x1, y1))
					return null;
			}
		}

		// ports on diamonds/ellipses slide onto the outline (the first/last run is vertical in a top-down layout)
		pts[0] = OntoOutline(p.S, pts[0]);
		pts[^1] = OntoOutline(p.T, pts[^1]);
		return pts;
	}

	// Straight / single-Z candidate between facing ports (jog in the middle of the gap): same shape for every such edge,
	// accepted only when it is free of obstacles and neither overlaps nor crosses what is routed already.
	private static List<LayoutPoint>? Canonical(Plan p, IReadOnlyList<Box> boxes, IReadOnlyList<GroupBox> groups, List<Seg> routed)
	{
		// A back edge that leaves through a side loops around the whole drawing: out to the outermost lane, along it, and back in.
		if (p.Back && p.SSide is 0 or 2)
		{
			var left = p.SSide == 2;
			var edgeX = left
				? Math.Min(boxes.Min(b => b.X), groups.Count > 0 ? groups.Min(g => g.X) : double.MaxValue) - 24
				: Math.Max(boxes.Max(b => b.Right), groups.Count > 0 ? groups.Max(g => g.X + g.W) : double.MinValue) + 24;
			List<LayoutPoint> loop = [p.SPort, new LayoutPoint(edgeX, p.SPort.Y), new LayoutPoint(edgeX, p.TPort.Y), p.TPort];
			return AcceptWithoutOverlap(p, Simplify(loop), boxes, groups, routed);
		}

		var verticalFlow = p.SSide is 1 && p.TSide is 3;
		var horizontalFlow = p.SSide is 0 && p.TSide is 2;
		if (!verticalFlow && !horizontalFlow)
			return null;
		var a = p.SPort;
		var b = p.TPort;
		List<LayoutPoint> pts;
		if (verticalFlow)
		{
			if (Math.Abs(a.X - b.X) < 0.5)
			{
				pts = [a, b];
			}
			else
			{
				var lo = a.Y + 12;
				var hi = b.Y - 22;
				if (lo > hi)
					return null;
				var y = p.Edge.LabelW > 0 ? lo : (lo + hi) / 2;
				pts = [a, new LayoutPoint(a.X, y), new LayoutPoint(b.X, y), b];
			}
		}
		else if (Math.Abs(a.Y - b.Y) < 0.5)
		{
			pts = [a, b];
		}
		else
		{
			var lo = a.X + 12;
			var hi = b.X - 22;
			if (lo > hi)
				return null;
			var x = p.Edge.LabelW > 0 ? lo : (lo + hi) / 2;
			pts = [a, new LayoutPoint(x, a.Y), new LayoutPoint(x, b.Y), b];
		}

		return AcceptWithoutOverlap(p, Simplify(pts), boxes, groups, routed);
	}

	private static List<LayoutPoint>? AcceptWithoutOverlap(
		Plan p,
		List<LayoutPoint> pts,
		IReadOnlyList<Box> boxes,
		IReadOnlyList<GroupBox> groups,
		List<Seg> routed
	)
	{
		if (ValidatePath(p, pts, boxes, groups) is not { } ok)
			return null;
		for (var i = 0; i < ok.Count - 1; i++)
		{
			var seg = new Seg(ok[i].X, ok[i].Y, ok[i + 1].X, ok[i + 1].Y);
			foreach (var r in routed)
			{
				if (seg.Horizontal == r.Horizontal)
				{
					if (
						seg.Horizontal && Math.Abs(seg.Y0 - r.Y0) < CrowdedGap && Math.Min(Math.Max(seg.X0, seg.X1), Math.Max(r.X0, r.X1)) - Math.Max(
							Math.Min(seg.X0, seg.X1),
							Math.Min(r.X0, r.X1)
						) > 6
					)
						return null;
					if (
						!seg.Horizontal && Math.Abs(seg.X0 - r.X0) < CrowdedGap && Math.Min(Math.Max(seg.Y0, seg.Y1), Math.Max(r.Y0, r.Y1)) - Math.Max(
							Math.Min(seg.Y0, seg.Y1),
							Math.Min(r.Y0, r.Y1)
						) > 6
					)
						return null;
				}
				else if (SegmentsCross(seg, r))
				{
					return null;
				}
			}
		}

		return ok;
	}

	private static bool IsHorizontal(double y0, double y1) => Math.Abs(y0 - y1) < 0.01;

	private static bool SegmentsCross(Seg h, Seg v) => SegmentsCross(new(h.X0, h.Y0), new(h.X1, h.Y1), new(v.X0, v.Y0), new(v.X1, v.Y1));

	private static bool SegmentsCross(LayoutPoint a, LayoutPoint b, LayoutPoint c, LayoutPoint d)
	{
		static bool Inside(double value, double start, double end) => value > Math.Min(start, end) + 0.5 && value < Math.Max(start, end) - 0.5;

		return IsHorizontal(a.Y, b.Y) ? Inside(c.X, a.X, b.X) && Inside(a.Y, c.Y, d.Y) : Inside(a.X, c.X, d.X) && Inside(c.Y, a.Y, b.Y);
	}

	private static LayoutPoint OntoOutline(Box b, LayoutPoint q)
	{
		if (b.Outline is not (PortOutline.Diamond or PortOutline.Ellipse))
			return q;
		var onTopBottom = Math.Abs(q.Y - b.Y) < 1.5 || Math.Abs(q.Y - b.Bottom) < 1.5;
		if (onTopBottom)
		{
			var projected = PortOn(b, q.Y >= b.Cy ? 1 : 3, Math.Clamp((q.X - b.X) / b.W, 0, 1));
			return new LayoutPoint(q.X, projected.Y);
		}

		var side = PortOn(b, q.X >= b.Cx ? 0 : 2, Math.Clamp((q.Y - b.Y) / b.H, 0, 1));
		return new LayoutPoint(side.X, q.Y);
	}

	// jog → column → jog (four bends) becomes one jog next to the source and a long straight run into the target
	// (the shape mermaid.js draws), when that stays clear of obstacles.
	private static List<LayoutPoint> ReduceBends(List<LayoutPoint> pts, Plan p, IReadOnlyList<Box> boxes, IReadOnlyList<GroupBox> groups)
	{
		// labelled edges keep their label column: it is what keeps neighbouring pills apart
		if (pts.Count != 6 || p.Edge.LabelW > 0)
			return pts;
		var vertical = Math.Abs(pts[0].X - pts[1].X) < 0.01 && Math.Abs(pts[1].Y - pts[2].Y) < 0.01 && Math.Abs(pts[2].X - pts[3].X) < 0.01 && Math.Abs(
			pts[3].Y - pts[4].Y
		) < 0.01 && Math.Abs(pts[4].X - pts[5].X) < 0.01;
		var horizontal = Math.Abs(pts[0].Y - pts[1].Y) < 0.01 && Math.Abs(pts[1].X - pts[2].X) < 0.01 && Math.Abs(pts[2].Y - pts[3].Y) < 0.01 && Math.Abs(
			pts[3].X - pts[4].X
		) < 0.01 && Math.Abs(pts[4].Y - pts[5].Y) < 0.01;
		if (!vertical && !horizontal)
			return pts;
		// forward only: the long run must continue in the flow direction
		if (vertical ? !(pts[5].Y > pts[0].Y && pts[1].Y > pts[0].Y) : !(pts[5].X > pts[0].X && pts[1].X > pts[0].X))
			return pts;
		List<LayoutPoint> candidate = vertical
			? [pts[0], pts[1], new LayoutPoint(pts[4].X, pts[1].Y), pts[5]]
			: [pts[0], pts[1], new LayoutPoint(pts[1].X, pts[4].Y), pts[5]];
		return ValidatePath(p, Simplify(candidate), boxes, groups) ?? pts;
	}

	// Z-bends between the same two layers jog at one shared coordinate (a bus line in the gap), so fans and merges look
	// uniform and mirror-symmetric instead of each jogging at its own height.
	private static void UniformJogs(List<Plan> plans, Dictionary<int, List<LayoutPoint>> polylines, IReadOnlyList<Box> boxes, IReadOnlyList<GroupBox> groups)
	{
		var zs = new List<(Plan Plan, bool Vertical)>();
		foreach (var p in plans)
		{
			var pts = polylines[p.Edge.Index];
			if (pts.Count != 4)
				continue;
			var vertical = Math.Abs(pts[0].X - pts[1].X) < 0.01 && Math.Abs(pts[1].Y - pts[2].Y) < 0.01 && Math.Abs(pts[2].X - pts[3].X) < 0.01;
			var horizontal = Math.Abs(pts[0].Y - pts[1].Y) < 0.01 && Math.Abs(pts[1].X - pts[2].X) < 0.01 && Math.Abs(pts[2].Y - pts[3].Y) < 0.01;
			if (vertical && p.T.Cy > p.S.Cy + 1)
				zs.Add((p, true));
			else if (horizontal && p.T.Cx > p.S.Cx + 1)
				zs.Add((p, false));
		}

		foreach (var grp in zs.GroupBy(
			z => (z.Vertical, Math.Round((z.Vertical ? z.Plan.S.Cy : z.Plan.S.Cx) / 8), Math.Round((z.Vertical ? z.Plan.T.Cy : z.Plan.T.Cx) / 8))
		))
		{
			var list = grp.ToList();
			if (list.Count < 2)
				continue;
			var vertical = grp.Key.Vertical;
			// every jog keeps MinEnd of straight line at both ends when the gap allows it, and the old margins when it does not
			var from = list.Max(z => vertical ? z.Plan.S.Bottom : z.Plan.S.Right);
			var to = list.Min(z => vertical ? z.Plan.T.Y : z.Plan.T.X);
			var lo = from + MinEnd;
			var hi = to - MinEnd;
			if (lo > hi)
			{
				lo = from + 12;
				hi = to - 22;
			}

			if (lo > hi)
				continue;
			// labelled gaps jog right under the source so the pill has the long run; plain gaps jog at the middle
			var target = list.Any(z => z.Plan.Edge.LabelW > 0) ? lo : (lo + hi) / 2;

			// jogs whose runs overlap (a fan crossing a fan) get their own lane next to each other instead of sharing one line
			(double A, double B) Span(Plan pl)
			{
				var pts = polylines[pl.Edge.Index];
				var a = vertical ? pts[1].X : pts[1].Y;
				var b = vertical ? pts[2].X : pts[2].Y;
				return (Math.Min(a, b), Math.Max(a, b));
			}

			var lane = list.ToDictionary(z => z.Plan.Edge.Index, _ => target);
			var sorted = list.OrderBy(z => Span(z.Plan).A).ToList();
			var clusters = new List<List<(Plan Plan, bool Vertical)>>();
			foreach (var z in sorted)
			{
				var (a, b) = Span(z.Plan);
				var home = clusters.FirstOrDefault(c => c.Any(o =>
				{
					var (oa, ob) = Span(o.Plan);
					return a < ob - 2 && b > oa + 2;
				}));
				if (home is null)
					clusters.Add([z]);
				else
					home.Add(z);
			}

			// jogs that cross each other need lanes of their own, which matters more than 20px ends: when the gap is too tight for
			// both, the lanes take the room and the ends give way
			var laneGap = 14d;
			var widest = clusters.Max(c => c.Count);
			if (widest > 1 && hi - lo < (widest - 1) * laneGap)
			{
				lo = from + 8;
				hi = to - 8;
				laneGap = Math.Clamp((hi - lo) / (widest - 1), CrowdedGap + 1, 14);
				target = (lo + hi) / 2;
				foreach (var z in list)
					lane[z.Plan.Edge.Index] = target;
			}

			foreach (var c in clusters.Where(c => c.Count > 1))
			{
				var ordered = c.OrderBy(z => vertical ? z.Plan.S.Cx : z.Plan.S.Cy).ToList();
				for (var i = 0; i < ordered.Count; i++)
					lane[ordered[i].Plan.Edge.Index] = Math.Clamp(target + ((i - ((ordered.Count - 1) / 2.0)) * laneGap), lo, hi);
			}

			foreach (var (plan, _) in list)
			{
				var pts = polylines[plan.Edge.Index];
				var at = lane[plan.Edge.Index];
				List<LayoutPoint> moved = vertical
					? [pts[0], new LayoutPoint(pts[1].X, at), new LayoutPoint(pts[2].X, at), pts[3]]
					: [pts[0], new LayoutPoint(at, pts[1].Y), new LayoutPoint(at, pts[2].Y), pts[3]];
				// a lane that would run through a box is not taken: the route keeps the lane it had
				if (ValidatePath(plan, pts.ToList(), boxes, groups) is not null && ValidatePath(plan, moved.ToList(), boxes, groups) is null)
					continue;
				polylines[plan.Edge.Index] = moved;
			}

			// Two jogs on neighbouring lanes whose end run of the upper one and start run of the lower one would sit on the
			// same line: slide the lower one's start port aside so the two cross cleanly instead of merging into one rail.
			foreach (var c in clusters.Where(c => c.Count > 1))
			{
				var byLane = c.OrderBy(z => lane[z.Plan.Edge.Index]).ToList();
				for (var i = 0; i < byLane.Count; i++)
				{
					for (var j = i + 1; j < byLane.Count; j++)
					{
						var upper = polylines[byLane[i].Plan.Edge.Index];
						var lowerPlan = byLane[j].Plan;
						var lower = polylines[lowerPlan.Edge.Index];
						var upperEnd = vertical ? upper[3].X : upper[3].Y;
						var lowerStart = vertical ? lower[0].X : lower[0].Y;
						if (Math.Abs(upperEnd - lowerStart) > 2)
							continue;
						var lo2 = vertical ? lowerPlan.S.X + 6 : lowerPlan.S.Y + 6;
						var hi2 = vertical ? lowerPlan.S.Right - 6 : lowerPlan.S.Bottom - 6;
						var shifted = lowerStart + 8 <= hi2 ? lowerStart + 8 : lowerStart - 8;
						if (shifted < lo2 || shifted > hi2)
							continue;
						polylines[lowerPlan.Edge.Index] = vertical
							? [new LayoutPoint(shifted, lower[0].Y), new LayoutPoint(shifted, lower[1].Y), lower[2], lower[3]]
							: [new LayoutPoint(lower[0].X, shifted), new LayoutPoint(lower[1].X, shifted), lower[2], lower[3]];
					}
				}
			}
		}
	}

	// A port on the top of a box at x would run straight up through the header of a group the box is in and the other end is not
	// in, across that group's title text.
	private static bool UnderTitle(Box b, int side, double x, Box other, IReadOnlyList<GroupBox> groups) =>
		side == 3 && groups.Any(
			g => g.LabelW > 0 && g.NodeIds.Contains(b.MemberId) && !g.NodeIds.Contains(other.MemberId) && x >= g.TitleX -
				(g.TitleAtEnd ? Margin : 0) && x < g.TitleX + g.LabelW + Margin
		);

	private static bool PortTaken(List<Plan> plans, Plan self, Box box, int side, double x, double y)
	{
		foreach (var q in plans)
		{
			if (ReferenceEquals(q, self))
				continue;
			foreach (var (b, sd, port) in new[] { (q.S, q.SSide, q.SPort), (q.T, q.TSide, q.TPort) })
			{
				if (b.Id == box.Id && sd == side && Math.Abs(port.X - x) + Math.Abs(port.Y - y) < 12)
					return true;
			}
		}
		return false;
	}

	private sealed record Pushed(Action Undo);

	private static List<LayoutPoint> Simplify(List<LayoutPoint> pts)
	{
		var r = new List<LayoutPoint>();
		foreach (var p in pts)
		{
			if (r.Count > 0 && Math.Abs(r[^1].X - p.X) < 0.01 && Math.Abs(r[^1].Y - p.Y) < 0.01)
				continue;
			while (r.Count >= 2)
			{
				var a = r[^2];
				var b = r[^1];
				var sameX = Math.Abs(a.X - b.X) < 0.01 && Math.Abs(b.X - p.X) < 0.01;
				var sameY = Math.Abs(a.Y - b.Y) < 0.01 && Math.Abs(b.Y - p.Y) < 0.01;
				if (!sameX && !sameY)
					break;
				r.RemoveAt(r.Count - 1);
			}
			r.Add(p);
		}
		return r;
	}

	// ---- label placement ------------------------------------------------------------------------------------

	private static LayoutPoint? PlaceLabel(
		List<LayoutPoint> pts,
		RouteEdge e,
		IReadOnlyList<Box> boxes,
		IReadOnlyList<GroupBox> groups,
		List<(double X0, double Y0, double X1, double Y1)> placed,
		List<Seg> routed,
		LayoutPoint? preferred = null
	)
	{
		var segs = new List<(int I, double Len)>();
		for (var i = 0; i < pts.Count - 1; i++)
		{
			var len = Math.Abs(pts[i + 1].X - pts[i].X) + Math.Abs(pts[i + 1].Y - pts[i].Y);
			segs.Add((i, len));
		}

		LayoutPoint? best = null;
		var bestCost = double.MaxValue;
		var hw = (e.LabelW / 2) + 2;
		var hh = (e.LabelH / 2) + 2;
		var maxLen = Math.Max(1, segs.Max(s => s.Len));
		var candidates = new List<(double X, double Y, double Cost)>();
		foreach (var (i, len) in segs.OrderByDescending(s => s.Len).Take(3))
		{
			foreach (var f in new[] { 0.5, 0.35, 0.65, 0.25, 0.75, 0.15, 0.85 })
			{
				candidates.Add(
					(pts[i].X + ((pts[i + 1].X - pts[i].X) * f), pts[i].Y + ((pts[i + 1].Y - pts[i].Y) * f), ((1 - (len / maxLen)) * 30) +
						(Math.Abs(f - 0.5) * 20))
				);
			}
		}

		if (preferred is { } pref)
		{
			// the route may have been reshaped since the hint was made: keep the preferred spot on the line
			double bx = pts[0].X, by = pts[0].Y, bd = double.MaxValue;
			for (var i = 0; i < pts.Count - 1; i++)
			{
				var x = Math.Clamp(pref.X, Math.Min(pts[i].X, pts[i + 1].X), Math.Max(pts[i].X, pts[i + 1].X));
				var y = Math.Clamp(pref.Y, Math.Min(pts[i].Y, pts[i + 1].Y), Math.Max(pts[i].Y, pts[i + 1].Y));
				var d = Math.Abs(x - pref.X) + Math.Abs(y - pref.Y);
				if (d < bd)
				{
					bd = d;
					bx = x;
					by = y;
				}
			}

			candidates.Add((bx, by, -25));
		}

		// Sibling labels line up when anchored just before the arrowhead stub of the final run (like mermaid.js).
		var last = pts.Count - 2;
		var lastLen = segs[last].Len;
		var along = Math.Abs(pts[last + 1].X - pts[last].X) > Math.Abs(pts[last + 1].Y - pts[last].Y) ? e.LabelW : e.LabelH;
		var back = Stub + (along / 2) + 6;
		if (lastLen >= back + (along / 2) + 6)
		{
			var t = back / lastLen;
			candidates.Add((pts[last + 1].X + ((pts[last].X - pts[last + 1].X) * t), pts[last + 1].Y + ((pts[last].Y - pts[last + 1].Y) * t), -10));
		}

		foreach (var (cx, cy, baseCost) in candidates)
		{
			{
				var cost = baseCost;
				var r = (X0: cx - hw, Y0: cy - hh, X1: cx + hw, Y1: cy + hh);
				foreach (var b in boxes)
				{
					if (r.X0 < b.Right && r.X1 > b.X && r.Y0 < b.Bottom && r.Y1 > b.Y)
						cost += 1000;
				}
				foreach (var g in groups)
				{
					// a label sitting on a subgraph border/header reads as belonging to neither side
					var overlaps = r.X0 < g.X + g.W && r.X1 > g.X && r.Y0 < g.Y + g.H && r.Y1 > g.Y;
					var inside = r.X0 >= g.X && r.X1 <= g.X + g.W && r.Y0 >= g.Y + 36 && r.Y1 <= g.Y + g.H;
					if (overlaps && !inside && !(r.X0 <= g.X && r.X1 >= g.X + g.W))
						cost += 90;
				}
				foreach (var l in placed)
				{
					if (r.X0 < l.X1 && r.X1 > l.X0 && r.Y0 < l.Y1 && r.Y1 > l.Y0)
						cost += 800;
				}
				foreach (var s in routed)
				{
					if (SegHitsRect(s, r) && !OnPath(s, pts))
						cost += 120;
				}
				if (cost < bestCost)
				{
					bestCost = cost;
					best = new LayoutPoint(cx, cy);
				}
			}
		}

		if (best is { } bp)
			placed.Add((bp.X - hw, bp.Y - hh, bp.X + hw, bp.Y + hh));
		return best;
	}

	private static bool OnPath(Seg s, List<LayoutPoint> pts)
	{
		for (var i = 0; i < pts.Count - 1; i++)
		{
			if (
				Math.Abs(pts[i].X - s.X0) < 0.01 && Math.Abs(pts[i].Y - s.Y0) < 0.01 && Math.Abs(pts[i + 1].X - s.X1) < 0.01 && Math.Abs(pts[i + 1].Y - s.Y1) <
					0.01
			)
				return true;
		}
		return false;
	}

	private static bool SegHitsRect(Seg s, (double X0, double Y0, double X1, double Y1) r)
	{
		var x0 = Math.Min(s.X0, s.X1);
		var x1 = Math.Max(s.X0, s.X1);
		var y0 = Math.Min(s.Y0, s.Y1);
		var y1 = Math.Max(s.Y0, s.Y1);
		return x1 > r.X0 && x0 < r.X1 && y1 > r.Y0 && y0 < r.Y1;
	}

	// ---- grid + A* ------------------------------------------------------------------------------------------

	private sealed class Grid
	{
		private readonly double[] _xs;
		private readonly double[] _ys;
		private readonly int[] _owner; // node index whose expanded interior contains the point, else -1
		private SearchSpace _space;
		private readonly double[] _hx;
		private readonly double[] _hy;
		private double _crossCost = CrossCost;
		private bool _countGridCrossings;
		private double _lengthWeight = 1;
		private readonly GroupBox[] _allGroups;
		private readonly MinHeap _pq = new();

		// routed segments bucketed by the grid lines/intervals a step could interact with; buckets keep routed order so the
		// step cost sums its terms exactly as a scan over every routed segment would
		private readonly SegBuckets _parallelOnRow; // horizontal segments within RouteGap of row y
		private readonly SegBuckets _crossingColumn; // vertical segments whose x falls in column interval [x, x+1]
		private readonly SegBuckets _parallelOnColumn; // vertical segments within RouteGap of column x
		private readonly SegBuckets _crossingRow; // horizontal segments whose y falls in row interval [y, y+1]
		private List<Seg> _routed = null!;

		internal Grid(IReadOnlyList<Box> boxes, IReadOnlyList<GroupBox> groups, List<Plan> plans)
		{
			_allGroups = [.. groups];
			var xs = new List<double>();
			var ys = new List<double>();
			foreach (var b in boxes)
			{
				xs.Add(b.X - Margin);
				xs.Add(b.X);
				xs.Add(b.Right);
				xs.Add(b.Right + Margin);
				ys.Add(b.Y - Margin);
				ys.Add(b.Y);
				ys.Add(b.Bottom);
				ys.Add(b.Bottom + Margin);
			}

			foreach (var g in groups)
			{
				xs.Add(g.X - Margin);
				xs.Add(g.X + g.W + Margin);
				ys.Add(g.Y - Margin);
				ys.Add(g.Y + g.H + Margin);
			}

			foreach (var p in plans)
			{
				foreach (var (port, side, stub) in new[] { (p.SPort, p.SSide, p.SStub), (p.TPort, p.TSide, p.TStub) })
				{
					var o = Out(port, side, stub);
					xs.Add(port.X);
					xs.Add(o.X);
					ys.Add(port.Y);
					ys.Add(o.Y);
				}
			}

			_xs = Dedupe(AddMidlines(xs));
			_ys = Dedupe(AddMidlines(ys));
			var n = _xs.Length * _ys.Length;
			_owner = new int[n];
			_owner.AsSpan().Fill(-1);
			for (var bi = 0; bi < boxes.Count; bi++)
			{
				// grid lines strictly inside the box's margin, found by binary search on the sorted lines
				var b = boxes[bi];
				var x1 = FirstAtOrAbove(_xs, b.Right + Margin - 0.01);
				var y0 = FirstAbove(_ys, b.Y - Margin + 0.01);
				var y1 = FirstAtOrAbove(_ys, b.Bottom + Margin - 0.01);
				for (var ix = FirstAbove(_xs, b.X - Margin + 0.01); ix < x1; ix++)
				{
					for (var iy = y0; iy < y1; iy++)
						_owner[(ix * _ys.Length) + iy] = bi;
				}
			}

			_space = SearchSpace.Rent(n);
			_hx = new double[_xs.Length];
			_hy = new double[_ys.Length];
			_parallelOnRow = new SegBuckets(_ys.Length);
			_crossingColumn = new SegBuckets(_xs.Length);
			_parallelOnColumn = new SegBuckets(_xs.Length);
			_crossingRow = new SegBuckets(_ys.Length);
		}

		internal void Release()
		{
			SearchSpace.Return(_space);
			_space = null!;
		}

		private static List<double> AddMidlines(List<double> v)
		{
			var s = Dedupe(v);
			var r = new List<double>(s);
			for (var i = 0; i + 1 < s.Length; i++)
			{
				var gap = s[i + 1] - s[i];
				if (gap < 18)
					continue;
				var mid = (s[i] + s[i + 1]) / 2;
				r.Add(mid);
				// wide gaps get a lane every 8px so bundles of parallel edges can each take their own line
				var lanes = Math.Min(10, (int)((gap - 24) / 8));
				for (var k = 1; k <= lanes / 2; k++)
				{
					r.Add(mid - (8 * k));
					r.Add(mid + (8 * k));
				}
			}
			return r;
		}

		// lines snapped to the half pixel, without repeats, ascending (the first of +0/-0 is kept, as Distinct would)
		private static double[] Dedupe(List<double> v)
		{
			var seen = Sets.New<double>(v.Count);
			var r = new List<double>(v.Count);
			foreach (var x in v)
			{
				var snapped = Math.Round(x * 2) / 2;
				if (seen.Add(snapped))
					r.Add(snapped);
			}
			r.Sort();
			return [.. r];
		}

		private int IndexOf(double[] a, double v)
		{
			var i = Array.BinarySearch(a, Math.Round(v * 2) / 2);
			return i >= 0 ? i : -1;
		}

		internal List<LayoutPoint>? Find(Plan p, IReadOnlyList<GroupBox> groups, List<Seg> routed)
		{
			if (p.SearchedAgainst is { } seen && SameSegments(seen, routed))
				return p.SearchResult is null ? null : [.. p.SearchResult];
			var path = Search(p, groups, routed);
			p.SearchedAgainst = Snapshot(routed);
			p.SearchResult = path is null ? null : [.. path];
			return path;
		}

		private static double[] Snapshot(List<Seg> routed)
		{
			var a = new double[routed.Count * 4];
			for (var i = 0; i < routed.Count; i++)
			{
				var s = routed[i];
				a[i * 4] = s.X0;
				a[(i * 4) + 1] = s.Y0;
				a[(i * 4) + 2] = s.X1;
				a[(i * 4) + 3] = s.Y1;
			}
			return a;
		}

		private static bool SameSegments(double[] seen, List<Seg> routed)
		{
			if (seen.Length != routed.Count * 4)
				return false;
			for (var i = 0; i < routed.Count; i++)
			{
				var s = routed[i];
				// bitwise equality: the search must see exactly the same numbers to give exactly the same answer
				if (!seen[i * 4].Equals(s.X0) || !seen[(i * 4) + 1].Equals(s.Y0) || !seen[(i * 4) + 2].Equals(s.X1) || !seen[(i * 4) + 3].Equals(s.Y1))
					return false;
			}
			return true;
		}

		private void IndexRouted(List<Seg> routed)
		{
			_routed = routed;
			_parallelOnRow.Clear();
			_crossingColumn.Clear();
			_parallelOnColumn.Clear();
			_crossingRow.Clear();
			// bucket bounds are a little looser than the tests in StepCost: a bucket may hold a segment that adds nothing,
			// never miss one that adds something
			const double slack = 1;
			for (var i = 0; i < routed.Count; i++)
			{
				var s = routed[i];
				if (s.Horizontal)
				{
					AddLines(_parallelOnRow, _ys, i, s.Y0 - RouteGap - slack, s.Y0 + RouteGap + slack);
					AddIntervals(_crossingRow, _ys, i, s.Y0 - slack, s.Y0 + slack);
				}
				else
				{
					AddLines(_parallelOnColumn, _xs, i, s.X0 - RouteGap - slack, s.X0 + RouteGap + slack);
					AddIntervals(_crossingColumn, _xs, i, s.X0 - slack, s.X0 + slack);
				}
			}
			_parallelOnRow.Build();
			_crossingColumn.Build();
			_parallelOnColumn.Build();
			_crossingRow.Build();
		}

		// grid lines strictly inside (lo, hi)
		private static void AddLines(SegBuckets b, double[] lines, int seg, double lo, double hi)
		{
			var first = FirstAbove(lines, lo);
			var last = FirstAbove(lines, hi) - 1;
			if (last >= 0 && lines[last] >= hi)
				last--;
			b.Add(seg, first, Math.Min(last, lines.Length - 1));
		}

		// intervals [lines[k], lines[k+1]] that overlap (lo, hi)
		private static void AddIntervals(SegBuckets b, double[] lines, int seg, double lo, double hi)
		{
			var first = Math.Max(0, FirstAbove(lines, lo) - 1);
			var last = Math.Min(lines.Length - 2, FirstAbove(lines, hi) - 1);
			b.Add(seg, first, last);
		}

		// index of the first grid line at or above v (lines.Length when none is)
		private static int FirstAtOrAbove(double[] lines, double v)
		{
			int lo = 0, hi = lines.Length;
			while (lo < hi)
			{
				var mid = (lo + hi) >>> 1;
				if (lines[mid] >= v)
					hi = mid;
				else
					lo = mid + 1;
			}
			return lo;
		}

		// index of the first grid line greater than v (lines.Length when none is)
		private static int FirstAbove(double[] lines, double v)
		{
			int lo = 0, hi = lines.Length;
			while (lo < hi)
			{
				var mid = (lo + hi) >>> 1;
				if (lines[mid] > v)
					hi = mid;
				else
					lo = mid + 1;
			}
			return lo;
		}

		private List<LayoutPoint>? Search(Plan p, IReadOnlyList<GroupBox> groups, List<Seg> routed)
		{
			var a = Out(p.SPort, p.SSide, p.SStub);
			var b = Out(p.TPort, p.TSide, p.TStub);
			var sx = IndexOf(_xs, a.X);
			var sy = IndexOf(_ys, a.Y);
			var tx = IndexOf(_xs, b.X);
			var ty = IndexOf(_ys, b.Y);
			if (sx < 0 || sy < 0 || tx < 0 || ty < 0)
				return null;

			var foreign = new List<GroupBox>();
			var common = new List<GroupBox>();
			foreach (var g in groups)
			{
				var hasS = g.NodeIds.Contains(p.S.MemberId);
				var hasT = g.NodeIds.Contains(p.T.MemberId);
				if (hasS && hasT)
					common.Add(g);
				else if (!hasS && !hasT)
					foreign.Add(g);
			}

			var version = _space.NextVersion();
			var states = _space.States;
			var steps = _space.Steps;
			// a loop around the outside is worth a long detour: crossing the forward edges is what makes it unreadable
			_crossCost = p.Back ? CrossCost * 3 : CrossCost;
			_countGridCrossings = p.Back;
			_lengthWeight = p.Back ? 0.6 : 1;
			IndexRouted(routed);
			var xs = _xs;
			var ys = _ys;
			var owner = _owner;
			var nxs = xs.Length;
			var ny = ys.Length;
			// the heuristic split per axis, summed exactly as Heuristic() sums it
			var hx = _hx;
			var hy = _hy;
			for (var i = 0; i < nxs; i++)
				hx[i] = Math.Abs(xs[i] - xs[tx]);
			for (var i = 0; i < ny; i++)
				hy[i] = Math.Abs(ys[i] - ys[ty]);
			var pq = _pq;
			pq.Clear();
			var startDir = p.SSide;
			var start = (((sx * ny) + sy) * 5) + startDir;
			states[start] = new SearchState(0, version, -1);
			pq.Enqueue(start, Heuristic(sx, sy, tx, ty));
			var endDir = (p.TSide + 2) % 4; // direction of the last move into the end stub
			var pops = 0;
			var goal = -1;
			while (pq.TryDequeue(out var cur, out var queuedAt))
			{
				if (++pops > 400_000)
					break;
				var dir = cur % 5;
				var cell = cur / 5;
				var cx = cell / ny;
				var cy = cell % ny;
				var cd = states[cur].Dist;
				if (cx == tx && cy == ty)
				{
					goal = cur;
					break;
				}

				// a stale entry (queued before this state's distance improved) pops after the entry for the improved distance,
				// whose expansion already gave every neighbour a distance at least as good: expanding again changes nothing
				if (queuedAt != cd + (hx[cx] + hy[cy]))
					continue;

				for (var nd = 0; nd < 4; nd++)
				{
					if (dir < 4 && nd == (dir + 2) % 4)
						continue;
					var nx = cx + Dx[nd];
					var nyy = cy + Dy[nd];
					if ((uint)nx >= (uint)nxs || (uint)nyy >= (uint)ny)
						continue;
					var own = owner[(nx * ny) + nyy];
					if (own >= 0 && !(nx == tx && nyy == ty))
						continue;
					// a step's cost depends on the step and on whether it bends, not on how the search got here
					var bent = dir < 4 && dir != nd;
					var key = (((cell * 4) + nd) * 2) + (bent ? 1 : 0);
					double cost;
					ref var step = ref steps[key];
					if (step.Stamp == version)
						cost = step.Cost;
					else
					{
						cost = StepCost(cx, cy, nx, nyy, nd, dir, foreign, common);
						step = new StepEntry(cost, version);
					}

					if (nx == tx && nyy == ty && nd != endDir)
						cost += BendCost;
					var nxt = (((nx * ny) + nyy) * 5) + nd;
					var nd2 = cd + cost;
					ref var state = ref states[nxt];
					if (state.Stamp == version && state.Dist <= nd2)
						continue;
					state = new SearchState(nd2, version, cur);
					pq.Enqueue(nxt, nd2 + (hx[nx] + hy[nyy]));
				}
			}

			if (goal < 0)
				return null;
			var path = new List<LayoutPoint>();
			for (var s = goal; s >= 0; s = states[s].Prev)
			{
				var cell = s / 5;
				path.Add(new LayoutPoint(xs[cell / ny], ys[cell % ny]));
			}
			path.Reverse();
			path.Insert(0, p.SPort);
			path.Add(p.TPort);
			return path;
		}

		// v lies inside the step from a to b. A loop around the outside also counts a crossing that falls exactly on a grid
		// line (charged to the step arriving there): otherwise it threads through the drawing at grid points for free.
		private bool Passes(double v, double a, double b)
		{
			if (Math.Abs(v - b) < 0.5 && _countGridCrossings)
				return Math.Abs(v - a) >= 0.5;
			return v > Math.Min(a, b) + 0.5 && v < Math.Max(a, b) - 0.5;
		}

		private double Heuristic(int x, int y, int tx, int ty) => Math.Abs(_xs[x] - _xs[tx]) + Math.Abs(_ys[y] - _ys[ty]);

		private double StepCost(int x, int y, int nx, int ny, int nd, int dir, List<GroupBox> foreign, List<GroupBox> common)
		{
			double x0 = _xs[x], y0 = _ys[y], x1 = _xs[nx], y1 = _ys[ny];
			var len = Math.Abs(x1 - x0) + Math.Abs(y1 - y0);
			var cost = len * _lengthWeight;
			if (dir < 4 && dir != nd)
				cost += BendCost;
			var mx = (x0 + x1) / 2;
			var my = (y0 + y1) / 2;
			foreach (var g in foreign)
			{
				if (mx > g.X && mx < g.X + g.W && my > g.Y && my < g.Y + g.H)
					cost += ForeignGroupCost + (len * 2);
				else if (RidesBorder(g, Math.Min(x0, x1), Math.Min(y0, y1), Math.Max(x0, x1), Math.Max(y0, y1)))
					cost += ForeignGroupCost + (len * 2);
				// running alongside a foreign subgraph border reads as belonging to it
				else if (nd is 0 or 2 && mx > g.X && mx < g.X + g.W && (Math.Abs(my - (g.Y - Margin)) < 0.6 || Math.Abs(my - (g.Y + g.H + Margin)) < 0.6))
					cost += len * 0.6;
				else if (nd is 1 or 3 && my > g.Y && my < g.Y + g.H && (Math.Abs(mx - (g.X - Margin)) < 0.6 || Math.Abs(mx - (g.X + g.W + Margin)) < 0.6))
					cost += len * 0.6;
			}
			foreach (var g in common)
			{
				if (!(mx > g.X && mx < g.X + g.W && my > g.Y && my < g.Y + g.H))
					cost += LeaveGroupCost + len;
			}

			foreach (var g in _allGroups)
			{
				// keep lines off the subgraph's title text
				if (g.LabelW > 0 && mx > g.X && mx < g.X + g.LabelW && my > g.Y && my < g.Y + 30)
					cost += 90 + len;
			}

			var horizontal = nd is 0 or 2;
			// the parallel and crossing candidates, merged back into routed order
			var par = horizontal ? _parallelOnRow.Of(y) : _parallelOnColumn.Of(x);
			var cross = horizontal ? _crossingColumn.Of(Math.Min(x, nx)) : _crossingRow.Of(Math.Min(y, ny));
			int pi = 0, ci = 0;
			while (pi < par.Length || ci < cross.Length)
			{
				var s = _routed[ci >= cross.Length || (pi < par.Length && par[pi] < cross[ci]) ? par[pi++] : cross[ci++]];
				if (s.Horizontal == horizontal)
				{
					// a parallel run a few px away reads as the same line, so it costs as much as running right on top of it
					var offset = horizontal ? Math.Abs(s.Y0 - y0) : Math.Abs(s.X0 - x0);
					var shared = horizontal
						? Math.Min(Math.Max(s.X0, s.X1), Math.Max(x0, x1)) - Math.Max(Math.Min(s.X0, s.X1), Math.Min(x0, x1))
						: Math.Min(Math.Max(s.Y0, s.Y1), Math.Max(y0, y1)) - Math.Max(Math.Min(s.Y0, s.Y1), Math.Min(y0, y1));
					if (offset < RouteGap && shared > 0.5)
						cost += OverlapCost + len;
				}
				else if (horizontal)
				{
					// s is vertical
					if (Passes(s.X0, x0, x1) && y0 > Math.Min(s.Y0, s.Y1) + 0.5 && y0 < Math.Max(s.Y0, s.Y1) - 0.5)
						cost += _crossCost;
				}
				else if (Passes(s.Y0, y0, y1) && x0 > Math.Min(s.X0, s.X1) + 0.5 && x0 < Math.Max(s.X0, s.X1) - 0.5)
				{
					cost += _crossCost;
				}
			}
			return cost;
		}
	}

	// one search state (cell x incoming direction): distance, the search that wrote it, and where it came from, side by side so
	// relaxing a neighbour touches one cache line
	private readonly record struct SearchState(double Dist, int Stamp, int Prev);

	private readonly record struct StepEntry(double Cost, int Stamp);

	/// <summary>
	/// Search state for one grid, reused across renders: entries are only valid for the search whose stamp they carry, so a reused
	/// space needs no clearing. At most one (bounded) space is cached; a concurrent render takes a fresh one.
	/// </summary>
	private sealed class SearchSpace
	{
		private static SearchSpace? Cached;
		internal SearchState[] States = [];
		internal StepEntry[] Steps = [];
		private int _version;

		internal static SearchSpace Rent(int cells)
		{
			var space = Interlocked.Exchange(ref Cached, null) ?? new SearchSpace();
			if (space.States.Length < cells * 5)
			{
				// fresh arrays are zeroed: stamp 0 never matches a search, which starts at 1
				space.States = new SearchState[cells * 5];
				space.Steps = new StepEntry[cells * 8];
				space._version = 0;
			}
			return space;
		}

		// the space kept for the next render is bounded (about 3 MB); a bigger grid's space is left to the GC
		private const int MaxCachedCells = 16_000;

		internal static void Return(SearchSpace space)
		{
			if (space.States.Length <= MaxCachedCells * 5)
				Volatile.Write(ref Cached, space);
		}

		internal int NextVersion()
		{
			if (_version == int.MaxValue)
			{
				Array.Clear(States, 0, States.Length);
				Array.Clear(Steps, 0, Steps.Length);
				_version = 0;
			}
			return ++_version;
		}
	}

	/// <summary>Segment indices per bucket (compressed rows), each bucket in ascending segment order; reused across searches.</summary>
	private sealed class SegBuckets(int buckets)
	{
		private readonly int[] _start = new int[buckets + 1];
		private readonly int[] _fill = new int[buckets];
		private readonly List<(int Seg, int Lo, int Hi)> _spans = [];
		private int[] _items = new int[64];

		internal void Clear() => _spans.Clear();

		internal void Add(int seg, int lo, int hi)
		{
			if (lo <= hi)
				_spans.Add((seg, lo, hi));
		}

		internal void Build()
		{
			Array.Clear(_start, 0, _start.Length);
			foreach (var (_, lo, hi) in _spans)
			{
				for (var b = lo; b <= hi; b++)
					_start[b + 1]++;
			}
			for (var b = 0; b < buckets; b++)
				_start[b + 1] += _start[b];
			if (_items.Length < _start[buckets])
				_items = new int[Math.Max(_start[buckets], _items.Length * 2)];
			Array.Copy(_start, _fill, buckets);
			foreach (var (seg, lo, hi) in _spans)
			{
				for (var b = lo; b <= hi; b++)
					_items[_fill[b]++] = seg;
			}
		}

		internal ReadOnlySpan<int> Of(int bucket) => _items.AsSpan(_start[bucket], _start[bucket + 1] - _start[bucket]);
	}

	/// <summary>
	/// The 4-ary min-heap of <c>PriorityQueue&lt;TElement, TPriority&gt;</c> with the same sift-up/sift-down rules, so equal
	/// priorities leave the queue in the same order; specialised to int states and double priorities (never NaN).
	/// </summary>
	private sealed class MinHeap
	{
		private double[] _priority = new double[256];
		private int[] _element = new int[256];
		private int _size;

		internal void Clear() => _size = 0;

		internal void Enqueue(int element, double priority)
		{
			if (_size == _priority.Length)
			{
				Array.Resize(ref _priority, _size * 2);
				Array.Resize(ref _element, _size * 2);
			}
			var i = _size++;
			while (i > 0)
			{
				var parent = (i - 1) >> 2;
				if (priority >= _priority[parent])
					break;
				_priority[i] = _priority[parent];
				_element[i] = _element[parent];
				i = parent;
			}
			_priority[i] = priority;
			_element[i] = element;
		}

		internal bool TryDequeue(out int element, out double priority)
		{
			if (_size == 0)
			{
				element = 0;
				priority = 0;
				return false;
			}
			element = _element[0];
			priority = _priority[0];
			var size = --_size;
			if (size == 0)
				return true;
			var pr = _priority;
			var el = _element;
			var nodePriority = pr[size];
			var nodeElement = el[size];
			var i = 0;
			int child;
			while ((child = (i << 2) + 1) < size)
			{
				// the first of the smallest children, picked with conditional selects: which child wins is data dependent,
				// so a branch on it mispredicts about every other time
				var min = child;
				var end = Math.Min(child + 4, size);
				for (var k = child + 1; k < end; k++)
					min += (k - min) & -(pr[k] < pr[min] ? 1 : 0);
				var minPriority = pr[min];
				if (nodePriority <= minPriority)
					break;
				pr[i] = minPriority;
				el[i] = el[min];
				i = min;
			}
			pr[i] = nodePriority;
			el[i] = nodeElement;
			return true;
		}
	}
}
