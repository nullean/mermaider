using Sugiyama.Internal;

namespace Sugiyama;

/// <summary>
/// Compound (hierarchical) layout: every subgraph is laid out on its own and then placed as ONE node of its parent, so subgraph
/// boxes can never overlap each other or foreign nodes. Edges are routed afterwards on the final absolute boxes by
/// <see cref="FlowEdgeRouter"/> (orthogonal, obstacle-aware, ports spread along the node sides).
/// </summary>
public static class HierarchicalLayout
{
	private sealed class Placed
	{
		internal Dictionary<string, (double X, double Y, double W, double H)> Nodes = [with(StringComparer.Ordinal)];
		internal List<GroupRect> Groups = [];
		internal double Width;
		internal double Height;

		/// <summary>Level-local routes (port → label column → port) for edges between plain nodes of this level, keyed by input edge index.</summary>
		internal Dictionary<int, (List<LayoutPoint> Points, LayoutPoint? Label)> Hints = [];
	}

	private sealed class GroupRect(string id, string label, double x, double y, double w, double h)
	{
		internal string Id = id;
		internal string Label = label;
		internal double X = x;
		internal double Y = y;
		internal double W = w;
		internal double H = h;
		internal List<GroupRect> Children = [];
		internal HashSet<string> NodeIds = [with(StringComparer.Ordinal)];
	}

	public static LayoutResult Compute(LayoutGraph input, LayoutOptions options)
	{
		var nodeById = input.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);

		// node -> ancestor subgraph path (first wins for overlapping membership)
		var paths = new Dictionary<string, List<string>>(StringComparer.Ordinal);

		void Walk(LayoutSubgraph sg, List<string> prefix)
		{
			var path = new List<string>(prefix) { sg.Id };
			foreach (var id in sg.NodeIds)
			{
				if (!paths.TryGetValue(id, out var existing) || existing.Count < path.Count)
					paths[id] = path;
			}
			foreach (var c in sg.Children)
				Walk(c, path);
		}

		foreach (var sg in input.Subgraphs)
			Walk(sg, []);

		var subById = new Dictionary<string, LayoutSubgraph>(StringComparer.Ordinal);

		void Index(LayoutSubgraph sg)
		{
			subById[sg.Id] = sg;
			foreach (var c in sg.Children)
				Index(c);
		}

		foreach (var sg in input.Subgraphs)
			Index(sg);

		// Global node ranks, only computed when some level has items that reference each other in a cycle
		var nodeRanks = new Lazy<Dictionary<string, int>>(() => BestNodeRanks(input, options, id => PathOf(id).Count == 0));

		List<string> PathOf(string node) => paths.TryGetValue(node, out var p) ? p : [];

		Placed LayoutLevel(IReadOnlyList<string> levelPath, IEnumerable<string> ownNodes, IEnumerable<LayoutSubgraph> childSubs, bool isRoot)
		{
			var depth = levelPath.Count;
			var itemNodes = new List<LayoutNode>();
			var childPlaced = new Dictionary<string, Placed>(StringComparer.Ordinal);
			var groupBoxSize = new Dictionary<string, (double W, double H)>(StringComparer.Ordinal);

			foreach (var id in ownNodes)
			{
				if (nodeById.TryGetValue(id, out var n))
					itemNodes.Add(n);
			}

			foreach (var child in childSubs)
			{
				var cp = LayoutLevel([.. levelPath, child.Id], DirectNodes(child), child.Children, false);
				childPlaced[child.Id] = cp;
				var w = cp.Width + (2 * options.GroupPadding);
				var h = cp.Height + options.GroupHeaderHeight + (2 * options.GroupPadding);
				// leave a free column beside the title so edges can enter the box without crossing its text
				w = Math.Max(w, Math.Max(80, 20 + (subById[child.Id].Label.Length * 7.8) + 44));
				groupBoxSize[child.Id] = (w, h);
				itemNodes.Add(new LayoutNode("\u0001sg:" + child.Id, w, h));
			}

			string ItemOf(string node)
			{
				var p = PathOf(node);
				return p.Count > depth ? "\u0001sg:" + p[depth] : node;
			}

			bool InLevel(string node)
			{
				var p = PathOf(node);
				if (p.Count < depth)
					return false;
				for (var i = 0; i < depth; i++)
				{
					if (p[i] != levelPath[i])
						return false;
				}
				return true;
			}

			var itemEdges = new List<LayoutEdge>();
			var itemOrigin = new List<int>();
			for (var ei = 0; ei < input.Edges.Count; ei++)
			{
				var e = input.Edges[ei];
				if (!InLevel(e.Source) || !InLevel(e.Target))
					continue;
				var a = ItemOf(e.Source);
				var b = ItemOf(e.Target);
				if (a == b)
					continue;
				itemEdges.Add(e with { Source = a, Target = b });
				itemOrigin.Add(ei);
			}

			var placed = new Placed();
			if (itemNodes.Count == 0)
				return placed;

			// A pair of unlabelled parallel edges between the same two items lays out as one (ports aligned, parent centred over the target)
			var firstOf = new HashSet<(string, string)>();
			var parallel = itemEdges.Where(e => e.LabelWidth <= 0).GroupBy(e => (e.Source, e.Target)).ToDictionary(g => g.Key, g => g.Count());
			var distinct = Enumerable
				.Range(0, itemEdges.Count)
				.Where(
					i => itemEdges[i].LabelWidth > 0 || parallel[(itemEdges[i].Source, itemEdges[i].Target)] != 2 || firstOf.Add(
						(itemEdges[i].Source, itemEdges[i].Target)
					)
				)
				.ToList();
			if (distinct.Count != itemEdges.Count)
			{
				itemOrigin = distinct.Select(i => itemOrigin[i]).ToList();
				itemEdges = distinct.Select(i => itemEdges[i]).ToList();
			}

			// Mutually-referencing items (a cycle through subgraph boxes) are ordered by the order that turns the fewest edges backwards;
			// only the layout copy of the edges is re-oriented.
			var (byRank, closing) = OrientByNodeRanks(
				itemNodes.Select(n => n.Id).ToList(),
				OrientByMajority(itemEdges),
				itemOrigin,
				input.Edges,
				ItemOf,
				nodeRanks.Value
			);
			itemEdges = byRank;
			if (closing >= 0)
			{
				// the one edge that runs against the flow of the nodes closes the loop: it is drawn around the outside, not laid out
				itemOrigin.RemoveAt(closing);
				itemEdges.RemoveAt(closing);
			}

			itemEdges = OrientCycles(itemNodes.Select(n => n.Id).ToList(), itemEdges);

			// A long back edge (closing a cycle of three or more items) is drawn as a loop around the outside; keeping it in the
			// layout only drags its chain of dummy nodes beside the forward flow and unbalances it. Two-item cycles stay (they
			// need their label columns).
			var itemIds = itemNodes.Select(n => n.Id).ToList();
			var order = GreedyOrder(itemIds, itemEdges);
			var pairs = itemEdges.Select(e => (e.Source, e.Target)).ToHashSet();
			var keep = Enumerable
				.Range(0, itemEdges.Count)
				.Where(i => order[itemEdges[i].Source] <= order[itemEdges[i].Target] || pairs.Contains((itemEdges[i].Target, itemEdges[i].Source)))
				.ToList();
			// (a single loop-closing edge only: dense graphs with many back edges keep them in the layout)
			if (keep.Count == itemEdges.Count - 1)
			{
				itemOrigin = keep.Select(i => itemOrigin[i]).ToList();
				itemEdges = keep.Select(i => itemEdges[i]).ToList();
			}

			var perRow = ComponentsPerRow(itemNodes, itemEdges);
			var levelOptions = options with
			{
				Padding = 0,
				SeparateComponents = true,
				MaxComponentsPerRow = perRow,
				PortAwareLayout = false,
				BalancedPlacement = true,
				CrossingRestarts = Math.Max(options.CrossingRestarts, 16),
			};
			var flat = SugiyamaLayout.Compute(new LayoutGraph(input.Direction, itemNodes, itemEdges, []), levelOptions);

			// Routes between two plain nodes of this level follow the layout's own columns (uniform jogs, label columns).
			{
				foreach (var fe in flat.Edges)
				{
					if (fe.OriginalIndex >= itemEdges.Count || fe.Points.Count < 2)
						continue;
					var item = itemEdges[fe.OriginalIndex];
					var orig = input.Edges[itemOrigin[fe.OriginalIndex]];
					if (
						item.Source.StartsWith("\u0001sg:", StringComparison.Ordinal) || item.Target.StartsWith("\u0001sg:", StringComparison.Ordinal) ||
						orig.SourceGroup is not null || orig.TargetGroup is not null
					)
						continue;
					var pts = fe.Points.ToList();
					if (item.Source != orig.Source)
						pts.Reverse();
					placed.Hints[itemOrigin[fe.OriginalIndex]] = (pts, fe.LabelPosition);
				}
			}

			foreach (var n in flat.Nodes)
			{
				if (n.Id.StartsWith("\u0001sg:", StringComparison.Ordinal))
				{
					var gid = n.Id["\u0001sg:".Length..];
					var cp = childPlaced[gid];
					var sg = subById[gid];
					var box = new GroupRect(gid, sg.Label, n.X, n.Y, n.Width, n.Height);
					var ox = n.X + options.GroupPadding + ((n.Width - (2 * options.GroupPadding) - cp.Width) / 2);
					var oy = n.Y + options.GroupHeaderHeight + options.GroupPadding;
					foreach (var (id, r) in cp.Nodes)
					{
						placed.Nodes[id] = (r.X + ox, r.Y + oy, r.W, r.H);
						_ = box.NodeIds.Add(id);
					}
					foreach (var g in cp.Groups)
					{
						var shifted = Shift(g, ox, oy);
						box.Children.Add(shifted);
						foreach (var id in shifted.NodeIds)
							_ = box.NodeIds.Add(id);
					}
					placed.Groups.Add(box);
				}
				else
				{
					placed.Nodes[n.Id] = (n.X, n.Y, n.Width, n.Height);
				}
			}

			placed.Width = flat.Width;
			placed.Height = flat.Height;
			return placed;
		}

		IEnumerable<string> DirectNodes(LayoutSubgraph sg) => sg.NodeIds.Where(id => PathOf(id).Count > 0 && PathOf(id)[^1] == sg.Id);

		var rootNodes = input.Nodes.Select(n => n.Id).Where(id => PathOf(id).Count == 0).ToList();
		// Flat compound layout (mermaid's dagre layout): one layout of the whole graph instead of one per subgraph level.
		var flatRoot = options.CompoundLayout == CompoundLayoutMode.Flat && input.Subgraphs.Count > 0;
		var root = flatRoot ? FlatRoot(input, options) : LayoutLevel([], rootNodes, input.Subgraphs, true);

		var before = root.Nodes.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
		if (input.Subgraphs.Count > 0 && !flatRoot)
		{
			ReduceCrossingsBySwaps(root.Nodes, input, PathOf);
			if (input.Direction is LayoutDirection.TD or LayoutDirection.BT && ReorderGroups(root, input))
				ReduceCrossingsBySwaps(root.Nodes, input, PathOf);
			CentreFansUnderParents(root.Nodes, root.Groups, input, options);
			ClearGroupShadows(root.Nodes, root.Groups, input, options);
		}
		var moved = root.Nodes.Where(kv => before[kv.Key] != kv.Value).Select(kv => kv.Key).ToHashSet(StringComparer.Ordinal);

		if (input.Subgraphs.Count > 0)
			RoomForLanes(root, input);

		if (input.Direction is LayoutDirection.LR or LayoutDirection.RL)
			GrowForPorts(root, input, moved);

		var pad = options.Padding;
		var abs = new List<FlowEdgeRouter.Box>();
		foreach (var (id, r) in root.Nodes)
			abs.Add(new FlowEdgeRouter.Box(id, r.X + pad, r.Y + pad, r.W, r.H, nodeById[id].Outline));
		var groupBoxes = new List<FlowEdgeRouter.GroupBox>();

		// A line from above into a group comes down through its header, at its member's centre.
		List<(double X, bool Straight)> DropsInto(GroupRect g)
		{
			var drops = new List<(double X, bool Straight)>();
			foreach (var e in input.Edges)
			{
				var fromInside = g.NodeIds.Contains(e.Source);
				if (fromInside == g.NodeIds.Contains(e.Target))
					continue;
				var (inside, outside) = fromInside ? (e.Source, e.Target) : (e.Target, e.Source);
				if (root.Nodes.TryGetValue(inside, out var member) && root.Nodes.TryGetValue(outside, out var other) && other.Y + other.H <= g.Y)
					drops.Add((member.X + (member.W / 2), Math.Abs(member.X + (member.W / 2) - other.X - (other.W / 2)) < 1));
			}

			return drops;
		}

		// A group too narrow to hold its title beside those lines, at either end, widens evenly, and so do the groups around it that
		// it would outgrow, when nothing is in the way of any of them.
		void WidenForTitle(GroupRect g, List<(GroupRect Group, IReadOnlyList<GroupRect> Siblings)> chain)
		{
			foreach (var c in g.Children)
				WidenForTitle(c, [.. chain, (c, g.Children)]);
			// only when they all want one column (with several the router weaves whatever the width) and one of them can then run straight
			var drops = DropsInto(g);
			if (!drops.Any(d => d.Straight) || drops.Max(d => d.X) - drops.Min(d => d.X) > 1)
				return;
			var width = FlowEdgeRouter.TitleWidth(g.Label, g.W) + 8;
			var needStart = drops.Max(d => g.X + width - d.X);
			var needEnd = drops.Max(d => d.X - (g.X + g.W - width));
			var by = Math.Min(needStart, needEnd);
			if (by <= 0 || by > width)
				return;
			// and, with several lines, room for a second port beside the centred one
			by += drops.Count > 1 ? 16 : 4;

			var grown = new List<(GroupRect Group, double By)>();
			for (var i = chain.Count - 1; i >= 0 && by > 0; i--)
			{
				var (group, siblings) = chain[i];
				double x0 = group.X - by, x1 = group.X + group.W + by;

				bool InTheWay(double x, double y, double w, double h) => x < x1 + 8 && x + w > x0 - 8 && y < group.Y + group.H && y + h > group.Y;

				if (
					siblings.Any(o => o != group && InTheWay(o.X, o.Y, o.W, o.H)) || root.Nodes.Any(
						n => !group.NodeIds.Contains(n.Key) && InTheWay(n.Value.X, n.Value.Y, n.Value.W, n.Value.H)
					)
				)
					return;
				grown.Add((group, by));
				// how much further the group around it has to reach to keep its margin
				by = i > 0 ? chain[i - 1].Group.X + 8 - x0 : 0;
				if (i > 0)
					by = Math.Max(by, x1 - (chain[i - 1].Group.X + chain[i - 1].Group.W - 8));
			}

			foreach (var (group, growth) in grown)
			{
				group.X -= growth;
				group.W += 2 * growth;
			}
		}

		foreach (var g in root.Groups)
			WidenForTitle(g, [(g, root.Groups)]);

		// The title moves to the other end of the header only when no line wants that end and one wants the usual place.
		bool TitleBelongsAtEnd(GroupRect g, double width)
		{
			var drops = DropsInto(g);
			// several lines into one box spread along its side, a quarter of its width either way
			double Spread((double X, bool Straight) d) =>
				drops.Count(o => o.X == d.X) > 1 ? root.Nodes.Values.Where(n => Math.Abs(n.X + (n.W / 2) - d.X) < 0.5).Max(n => n.W) / 4 : 0;

			return drops.Any(d => d.X - Spread(d) < g.X + width + 8) && !drops.Any(d => d.X + Spread(d) > g.X + g.W - width - 8);
		}

		void Flatten(GroupRect g)
		{
			var width = FlowEdgeRouter.TitleWidth(g.Label, g.W);
			groupBoxes.Add(new FlowEdgeRouter.GroupBox(g.Id, g.X + pad, g.Y + pad, g.W, g.H, g.NodeIds, width, TitleBelongsAtEnd(g, width)));
			foreach (var c in g.Children)
				Flatten(c);
		}

		foreach (var g in root.Groups)
			Flatten(g);

		var routeEdges = new List<FlowEdgeRouter.RouteEdge>();
		for (var i = 0; i < input.Edges.Count; i++)
		{
			var e = input.Edges[i];
			var hint = root.Hints.TryGetValue(i, out var h) && !moved.Contains(e.Source) && !moved.Contains(e.Target) ? h : default;
			routeEdges.Add(new FlowEdgeRouter.RouteEdge(i, e.Source, e.Target, e.LabelWidth, e.LabelHeight, e.SourceGroup, e.TargetGroup)
			{
				Hint = hint.Points?.Select(p => new LayoutPoint(p.X + pad, p.Y + pad)).ToList(),
				HintLabel = hint.Label is { } hl ? new LayoutPoint(hl.X + pad, hl.Y + pad) : null,
			});
		}

		var routes = FlowEdgeRouter.Route(abs, groupBoxes, routeEdges, input.Direction);

		// Bounds over everything that is drawn: nodes, subgraph boxes, route points and label pills. Content that sticks out
		// to the left/top (a route hugging a node, a pill centred on it) shifts the whole drawing so nothing is clipped.
		double minX = double.MaxValue, minY = double.MaxValue, maxX = 0, maxY = 0;

		void Grow(double x0, double y0, double x1, double y1)
		{
			minX = Math.Min(minX, x0);
			minY = Math.Min(minY, y0);
			maxX = Math.Max(maxX, x1);
			maxY = Math.Max(maxY, y1);
		}

		foreach (var b in abs)
			Grow(b.X, b.Y, b.X + b.W, b.Y + b.H);
		foreach (var g in groupBoxes)
			Grow(g.X, g.Y, g.X + g.W, g.Y + g.H);
		foreach (var r in routes)
		{
			foreach (var p in r.Points)
				Grow(p.X, p.Y, p.X, p.Y);
			if (r.LabelPosition is { } lp && r.OriginalIndex < input.Edges.Count)
			{
				var e = input.Edges[r.OriginalIndex];
				Grow(lp.X - (e.LabelWidth / 2), lp.Y - (e.LabelHeight / 2), lp.X + (e.LabelWidth / 2), lp.Y + (e.LabelHeight / 2));
			}
		}

		var dx = minX < pad ? pad - minX : 0;
		var dy = minY < pad ? pad - minY : 0;
		var width = maxX + dx;
		var height = maxY + dy;
		if (dx > 0 || dy > 0)
		{
			routes = routes.Select(
				r =>
					r with
					{
						Points = r.Points.Select(p => new LayoutPoint(p.X + dx, p.Y + dy)).ToList(),
						LabelPosition = r.LabelPosition is { } l ? new LayoutPoint(l.X + dx, l.Y + dy) : null,
					}
			).ToList();
		}

		var nodesOut = abs.Select(b => new LayoutNodeResult(b.Id, b.X + dx, b.Y + dy, b.W, b.H)).ToList();

		LayoutGroupResult ToResult(GroupRect g) => new(g.Id, g.Label, g.X + pad + dx, g.Y + pad + dy, g.W, g.H, g.Children.Select(ToResult).ToList());

		return new LayoutResult(width + pad, height + pad, nodesOut, routes, root.Groups.Select(ToResult).ToList());
	}

	/// <summary>
	/// Each level is laid out on its own, so a fan whose children all live in one top-level subgraph is placed without seeing
	/// the parent outside it (which sits in another subgraph or at the root). When a node fans out to two or more children
	/// (each with no other forward parent) that share one top-level subgraph, that subgraph slides along the cross axis so
	/// the fan is centred on its parent, provided the moved box stays clear of every other box.
	/// </summary>
	private static void CentreFansUnderParents(
		Dictionary<string, (double X, double Y, double W, double H)> nodes,
		List<GroupRect> roots,
		LayoutGraph input,
		LayoutOptions options
	)
	{
		var vertical = input.Direction is LayoutDirection.TD or LayoutDirection.BT;
		var sign = input.Direction is LayoutDirection.BT or LayoutDirection.RL ? -1 : 1;

		double Flow((double X, double Y, double W, double H) r) => sign * (vertical ? r.Y + (r.H / 2) : r.X + (r.W / 2));

		double Cross((double X, double Y, double W, double H) r) => vertical ? r.X + (r.W / 2) : r.Y + (r.H / 2);

		var forward = input
			.Edges
			.Where(
				e => e.Source != e.Target && nodes.ContainsKey(e.Source) && nodes.ContainsKey(e.Target) && e.SourceGroup is null &&
					e.TargetGroup is null && Flow(nodes[e.Target]) > Flow(nodes[e.Source]) + 1
			)
			.Select(e => (e.Source, e.Target))
			.Distinct()
			.ToList();
		var parentCount = forward.GroupBy(f => f.Target).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

		foreach (var grp in forward.GroupBy(f => f.Source))
		{
			var children = grp.Select(f => f.Target).Where(c => parentCount[c] == 1).ToList();
			if (children.Count < 2)
				continue;
			var id = grp.Key;
			var r = nodes[id];
			var target = (children.Min(c => Cross(nodes[c])) + children.Max(c => Cross(nodes[c]))) / 2;
			var delta = target - Cross(r);
			if (Math.Abs(delta) <= 6)
				continue;
			// the fan's children all sit in one top-level subgraph: that subgraph slides (by the opposite amount) when it is
			// clear of every other box and the parent is outside it
			var home = roots.Where(g => children.All(c => g.NodeIds.Contains(c)) && !g.NodeIds.Contains(id)).ToList();
			if (home.Count != 1)
				continue;
			var box = home[0];
			var shift = -delta;
			var (bx, by) = vertical ? (box.X + shift, box.Y) : (box.X, box.Y + shift);
			if (bx < 0 || by < 0)
				continue;

			static bool Hits(double ax, double ay, double aw, double ah, double x, double y, double w, double h, double m) =>
				ax < x + w + m && ax + aw > x - m && ay < y + h + m && ay + ah > y - m;

			var spacing = options.NodeSpacing / 2;
			var free = nodes.Where(kv => !box.NodeIds.Contains(kv.Key)).All(
				kv => !Hits(bx, by, box.W, box.H, kv.Value.X, kv.Value.Y, kv.Value.W, kv.Value.H, spacing)
			) && roots.Where(g => !ReferenceEquals(g, box)).All(g => !Hits(bx, by, box.W, box.H, g.X, g.Y, g.W, g.H, spacing));
			if (!free)
				continue;
			var (dx, dy) = vertical ? (shift, 0.0) : (0.0, shift);
			foreach (var n in box.NodeIds.Where(nodes.ContainsKey).ToList())
			{
				var q = nodes[n];
				nodes[n] = (q.X + dx, q.Y + dy, q.W, q.H);
			}

			var i = roots.IndexOf(box);
			roots[i] = Shift(box, dx, dy);
		}
	}

	/// <summary>
	/// A node that sits in the cross-axis shadow of a subgraph lying between it and some of its other targets would have to send
	/// those edges past the subgraph's border. It slides sideways, to the nearer side, until it clears the subgraph, provided
	/// the moved node stays clear of every other box. (mermaid.js places such a hub just beside the subgraph.)
	/// </summary>
	private static void ClearGroupShadows(
		Dictionary<string, (double X, double Y, double W, double H)> nodes,
		List<GroupRect> roots,
		LayoutGraph input,
		LayoutOptions options
	)
	{
		var vertical = input.Direction is LayoutDirection.TD or LayoutDirection.BT;
		var sign = input.Direction is LayoutDirection.BT or LayoutDirection.RL ? -1 : 1;

		double Flow(double x, double y, double w, double h) => sign * (vertical ? y + (h / 2) : x + (w / 2));

		var rootGroupOf = roots.SelectMany(g => g.NodeIds.Select(n => (n, g))).ToDictionary(t => t.n, t => t.g, StringComparer.Ordinal);
		var targetsOf = input
			.Edges
			.Where(e => e.Source != e.Target && e.SourceGroup is null && e.TargetGroup is null && nodes.ContainsKey(e.Source) && nodes.ContainsKey(e.Target))
			.GroupBy(e => e.Source, StringComparer.Ordinal)
			.ToDictionary(g => g.Key, g => g.Select(e => e.Target).Distinct(StringComparer.Ordinal).ToList(), StringComparer.Ordinal);
		var spacing = options.NodeSpacing;

		foreach (var id in nodes.Keys.Where(k => !rootGroupOf.ContainsKey(k) && targetsOf.ContainsKey(k)).ToList())
		{
			var r = nodes[id];
			var rFlow = Flow(r.X, r.Y, r.W, r.H);
			foreach (var g in roots)
			{
				var gFlow = Flow(g.X, g.Y, g.W, g.H);
				var gLo = vertical ? g.X : g.Y;
				var gHi = vertical ? g.X + g.W : g.Y + g.H;
				var lo = vertical ? r.X : r.Y;
				var hi = vertical ? r.X + r.W : r.Y + r.H;
				// the node is above (before) the subgraph and overlaps it across the flow...
				if (gFlow <= rFlow || hi <= gLo || lo >= gHi)
					continue;
				// ...and one of its targets lies beyond the subgraph, outside it
				var beyond = targetsOf[id].Any(t =>
				{
					if (g.NodeIds.Contains(t))
						return false;
					var q = nodes[t];
					return Flow(q.X, q.Y, q.W, q.H) > gFlow + ((vertical ? g.H : g.W) / 2);
				});
				if (!beyond)
					continue;
				var toHigh = gHi + (spacing / 2) - lo;
				var toLow = gLo - (spacing / 2) - hi;
				foreach (var shift in new[] { toHigh, toLow }.OrderBy(Math.Abs))
				{
					var nx = vertical ? r.X + shift : r.X;
					var ny = vertical ? r.Y : r.Y + shift;
					if (nx < 0 || ny < 0)
						continue;

					bool Hits(double x, double y, double w, double h) =>
						nx < x + w + (spacing / 2) && nx + r.W > x - (spacing / 2) && ny < y + h + (spacing / 2) && ny + r.H > y - (spacing / 2);

					var free = nodes.Where(kv => kv.Key != id).All(kv => !Hits(kv.Value.X, kv.Value.Y, kv.Value.W, kv.Value.H)) && roots.All(
						q => !Hits(q.X, q.Y, q.W, q.H)
					);
					if (!free)
						continue;
					nodes[id] = (nx, ny, r.W, r.H);
					r = nodes[id];
					rFlow = Flow(r.X, r.Y, r.W, r.H);
					break;
				}
			}
		}
	}

	/// <summary>
	/// Each level is laid out on its own, so edges crossing a subgraph border are invisible to its interior ordering.
	/// Here, on the composed boxes, adjacent same-layer siblings are swapped (span preserved) whenever that lowers the
	/// number of crossings between straight centre-to-centre edges.
	/// </summary>
	private static void ReduceCrossingsBySwaps(
		Dictionary<string, (double X, double Y, double W, double H)> nodes,
		LayoutGraph input,
		Func<string, List<string>> pathOf
	)
	{
		var vertical = input.Direction is LayoutDirection.TD or LayoutDirection.BT;
		var edges = input.Edges.Where(e => e.Source != e.Target && nodes.ContainsKey(e.Source) && nodes.ContainsKey(e.Target)).ToList();
		if (edges.Count is < 3 or > 80)
			return;

		(double X, double Y) C(string id) => (nodes[id].X + (nodes[id].W / 2), nodes[id].Y + (nodes[id].H / 2));

		bool Cross((double X, double Y) a, (double X, double Y) b, (double X, double Y) c, (double X, double Y) d)
		{
			static double Orient((double X, double Y) p, (double X, double Y) q, (double X, double Y) r) =>
				((q.X - p.X) * (r.Y - p.Y)) - ((q.Y - p.Y) * (r.X - p.X));

			var s1 = Orient(a, b, c) * Orient(a, b, d);
			var s2 = Orient(c, d, a) * Orient(c, d, b);
			return s1 < -1e-6 && s2 < -1e-6;
		}

		int Count()
		{
			var n = 0;
			for (var i = 0; i < edges.Count; i++)
			{
				var a = C(edges[i].Source);
				var b = C(edges[i].Target);
				for (var j = i + 1; j < edges.Count; j++)
				{
					var e = edges[j];
					if (e.Source == edges[i].Source || e.Target == edges[i].Target || e.Source == edges[i].Target || e.Target == edges[i].Source)
						continue;
					if (Cross(a, b, C(e.Source), C(e.Target)))
						n++;
				}
			}
			return n;
		}

		var layers = nodes
			.Keys
			.GroupBy(id => (string.Join('/', pathOf(id)), Math.Round(vertical ? C(id).Y : C(id).X)))
			.Where(g => g.Count() > 1)
			.Select(g => g.ToList())
			.ToList();

		var best = Count();
		for (var pass = 0; pass < 4 && best > 0; pass++)
		{
			var improved = false;
			foreach (var layer in layers)
			{
				layer.Sort((a, b) => (vertical ? nodes[a].X : nodes[a].Y).CompareTo(vertical ? nodes[b].X : nodes[b].Y));
				for (var i = 0; i + 1 < layer.Count; i++)
				{
					var a = layer[i];
					var b = layer[i + 1];
					var na = nodes[a];
					var nb = nodes[b];
					var gap = vertical ? nb.X - (na.X + na.W) : nb.Y - (na.Y + na.H);
					(double X, double Y, double W, double H) sa, sb;
					if (vertical)
					{
						sb = (na.X, nb.Y, nb.W, nb.H);
						sa = (na.X + nb.W + gap, na.Y, na.W, na.H);
					}
					else
					{
						sb = (nb.X, na.Y, nb.W, nb.H);
						sa = (na.X, na.Y + nb.H + gap, na.W, na.H);
					}

					nodes[a] = sa;
					nodes[b] = sb;
					var c = Count();
					if (c < best)
					{
						best = c;
						improved = true;
						layer[i] = b;
						layer[i + 1] = a;
					}
					else
					{
						nodes[a] = na;
						nodes[b] = nb;
					}
				}
			}

			if (!improved)
				break;
		}
	}

	/// <summary>
	/// Groups are placed as blocks, each ordered without sight of what lies outside it. Here neighbouring blocks trade places,
	/// and a group's contents are mirrored, whenever that leaves fewer crossings between straight centre-to-centre edges, or
	/// as many with clearly shorter ones. Every move keeps the span it works in, so nothing else is disturbed. Only for a flow
	/// that runs top to bottom or bottom to top: sideways, the same moves draw worse more often than better.
	/// </summary>
	private static bool ReorderGroups(Placed root, LayoutGraph input)
	{
		var edges = input.Edges.Where(e => e.Source != e.Target && root.Nodes.ContainsKey(e.Source) && root.Nodes.ContainsKey(e.Target)).ToList();
		if (edges.Count is < 3 or > 80 || root.Groups.Count == 0)
			return false;

		(double X, double Y) C(string id) => (root.Nodes[id].X + (root.Nodes[id].W / 2), root.Nodes[id].Y + (root.Nodes[id].H / 2));

		static double Orient((double X, double Y) p, (double X, double Y) q, (double X, double Y) r) =>
			((q.X - p.X) * (r.Y - p.Y)) - ((q.Y - p.Y) * (r.X - p.X));

		(int Crossings, double Length) Score()
		{
			var crossings = 0;
			var length = 0.0;
			for (var i = 0; i < edges.Count; i++)
			{
				var (a, b) = (C(edges[i].Source), C(edges[i].Target));
				length += Math.Abs(a.X - b.X);
				for (var j = i + 1; j < edges.Count; j++)
				{
					var e = edges[j];
					if (e.Source == edges[i].Source || e.Target == edges[i].Target || e.Source == edges[i].Target || e.Target == edges[i].Source)
						continue;
					var (c, d) = (C(e.Source), C(e.Target));
					if (Orient(a, b, c) * Orient(a, b, d) < -1e-6 && Orient(c, d, a) * Orient(c, d, b) < -1e-6)
						crossings++;
				}
			}

			return (crossings, length);
		}

		// moves a group or a node along the cross axis, a group with everything in it
		void Shift(GroupRect? group, string? node, double by)
		{
			if (group is null)
			{
				var r = root.Nodes[node!];
				root.Nodes[node!] = (r.X + by, r.Y, r.W, r.H);
				return;
			}

			foreach (var id in group.NodeIds.Where(root.Nodes.ContainsKey))
				Shift(null, id, by);
			var open = new Stack<GroupRect>([group]);
			while (open.Count > 0)
			{
				var g = open.Pop();
				g.X += by;
				foreach (var c in g.Children)
					open.Push(c);
			}
		}

		(double From, double To, double Start, double Size) Extent((GroupRect? Group, string? Node) item)
		{
			var (x, y, w, h) = item.Group is { } g ? (g.X, g.Y, g.W, g.H) : root.Nodes[item.Node!];
			return (y, y + h, x, w);
		}

		var containers = new List<(GroupRect? Group, List<GroupRect> Children)> { (null, root.Groups) };
		for (var i = 0; i < containers.Count; i++)
			containers.AddRange(containers[i].Children.Select(g => ((GroupRect?)g, g.Children)));

		// reflects a group's contents across its middle
		void Mirror(GroupRect g)
		{
			// about the middle of what is in it, not of the box: the title bar takes room on one side only
			var spans = g.NodeIds.Where(root.Nodes.ContainsKey).Select(id => Extent((null, id))).Concat(g.Children.Select(c => Extent((c, null)))).ToList();
			if (spans.Count == 0)
				return;
			var middle = (spans.Min(e => e.Start) + spans.Max(e => e.Start + e.Size)) / 2;
			foreach (var id in g.NodeIds.Where(root.Nodes.ContainsKey).ToList())
			{
				var r = root.Nodes[id];
				Shift(null, id, 2 * (middle - (r.X + (r.W / 2))));
			}

			var open = new Stack<GroupRect>(g.Children);
			while (open.Count > 0)
			{
				var c = open.Pop();
				c.X = (2 * middle) - c.X - c.W;
				foreach (var child in c.Children)
					open.Push(child);
			}
		}

		var best = Score();
		var changed = false;

		bool Better()
		{
			var now = Score();
			if (now.Crossings > best.Crossings || (now.Crossings == best.Crossings && now.Length > best.Length - 40))
				return false;
			best = now;
			return changed = true;
		}

		for (var pass = 0; pass < 4; pass++)
		{
			var improved = false;
			foreach (var (group, children) in containers)
			{
				var inChild = children.SelectMany(c => c.NodeIds).ToHashSet(StringComparer.Ordinal);
				var items = children
					.Select(c => (Group: (GroupRect?)c, Node: (string?)null))
					.Concat(
						(group is null
							? root.Nodes.Keys.Where(id => !inChild.Contains(id))
							: group.NodeIds.Where(id => root.Nodes.ContainsKey(id) && !inChild.Contains(id))).OrderBy(id => id, StringComparer.Ordinal).Select(
							id => (Group: (GroupRect?)null, Node: (string?)id)
						)
					)
					.ToList();

				for (var i = 0; i < items.Count; i++)
				{
					for (var j = 0; j < items.Count; j++)
					{
						var (a, b) = (items[i], items[j]);
						if (i == j || (a.Group is null && b.Group is null))
							continue;
						var (first, second) = (Extent(a), Extent(b));
						if (first.Start >= second.Start || Math.Min(first.To, second.To) - Math.Max(first.From, second.From) <= 0)
							continue;
						var gap = second.Start - (first.Start + first.Size);
						var (lo, hi) = (first.Start, second.Start + second.Size);
						var (from, to) = (Math.Min(first.From, second.From), Math.Max(first.To, second.To));
						// only neighbours: nothing else may stand in the span the two share
						if (
							gap < 0 || items
								.Where((_, k) => k != i && k != j)
								.Select(Extent)
								.Any(o => o.Start < hi && o.Start + o.Size > lo && o.From < to && o.To > from)
						)
							continue;
						Shift(a.Group, a.Node, second.Size + gap);
						Shift(b.Group, b.Node, -(first.Size + gap));
						if (Better())
						{
							improved = true;
							continue;
						}

						Shift(a.Group, a.Node, -(second.Size + gap));
						Shift(b.Group, b.Node, first.Size + gap);
					}
				}

				if (group is null)
					continue;
				Mirror(group);
				if (Better())
					improved = true;
				else
					Mirror(group);
			}

			if (!improved)
				break;
		}

		return changed;
	}

	/// <summary>
	/// Items that reference each other through a cycle are laid out in the order that turns the fewest edges backwards:
	/// a weighted greedy feedback-arc-set order, used only when it beats declaration order. Only edges
	/// inside a strongly connected component are re-oriented, and only in the layout copy.
	/// </summary>
	private static List<LayoutEdge> OrientCycles(List<string> ids, List<LayoutEdge> edges)
	{
		var scc = StronglyConnected(ids, edges);
		if (!edges.Any(e => scc[e.Source] == scc[e.Target]))
			return edges;

		var inner = edges.Where(e => scc[e.Source] == scc[e.Target]).ToList();
		var declared = ids.Select((id, i) => (id, i)).ToDictionary(t => t.id, t => t.i, StringComparer.Ordinal);
		var greedy = GreedyOrder(ids, inner);

		int Back(Dictionary<string, int> pos) => inner.Count(e => pos[e.Source] > pos[e.Target]);
		// Cycles whose edges all weigh the same have no better answer than the default cycle breaking; weighted ones
		// (several edges one way, few the other) follow whichever order turns the fewest edges backwards.
		var weighted = inner.GroupBy(e => (e.Source, e.Target)).Any(g => g.Count() > 1);
		if (!weighted && Back(greedy) >= Back(declared))
			return edges;
		var pos = Back(greedy) < Back(declared) ? greedy : declared;
		return edges.Select(
			e => scc[e.Source] == scc[e.Target] && pos[e.Source] > pos[e.Target] ? e with { Source = e.Target, Target = e.Source } : e
		).ToList();
	}

	/// <summary>
	/// Ranks the whole graph, trying the node order the layout was given and the order with the nodes that sit in no subgraph
	/// first, and keeps the ranking that turns the fewest edges backwards. Where cycles are broken depends on where the walk
	/// starts, and a cycle should be broken at the fewest edges; a tie takes the plain nodes first, the order mermaid.js walks them in.
	/// </summary>
	private static Dictionary<string, int> BestNodeRanks(LayoutGraph input, LayoutOptions options, Func<string, bool> inNoSubgraph)
	{
		var given = SugiyamaLayout.RankNodes(input, options);
		var looseFirst = input.Nodes.Where(n => inNoSubgraph(n.Id)).Concat(input.Nodes.Where(n => !inNoSubgraph(n.Id))).ToList();
		if (looseFirst.Count == 0 || looseFirst.Zip(input.Nodes, (a, b) => a.Id == b.Id).All(same => same))
			return given;

		var alternative = SugiyamaLayout.RankNodes(input with { Nodes = looseFirst }, options);

		int Backwards(Dictionary<string, int> r) => input.Edges.Count(e => r.TryGetValue(e.Source, out var a) && r.TryGetValue(e.Target, out var b) && a > b);

		return Backwards(given) < Backwards(alternative) ? given : alternative;
	}

	/// <summary>
	/// Items that reference each other through a cycle (three subgraphs feeding one another through different nodes) have no
	/// order at the item level, but the nodes inside them do. Each item in such a cycle is placed by the global rank at which its
	/// flow first leaves it, and the edges of the cycle are pointed along that order. Items outside a cycle are untouched.
	/// </summary>
	private static (List<LayoutEdge> Edges, int Closing) OrientByNodeRanks(
		List<string> ids,
		List<LayoutEdge> edges,
		List<int> origin,
		IReadOnlyList<LayoutEdge> nodeEdges,
		Func<string, string> itemOf,
		Dictionary<string, int> rank
	)
	{
		var scc = StronglyConnected(ids, edges);
		// only a cycle through two or more subgraph boxes: cycles between plain nodes keep the item-level ordering
		var boxesIn = ids
			.Where(i => i.StartsWith("\u0001sg:", StringComparison.Ordinal))
			.GroupBy(i => scc[i])
			.Where(g => g.Count() >= 2)
			.Select(g => g.Key)
			.ToHashSet();
		if (boxesIn.Count == 0)
			return (edges, -1);

		// the layout copy of an edge may be turned around; the node edge it came from is not
		var leaves = new Dictionary<string, int>(StringComparer.Ordinal);
		foreach (var oi in origin)
		{
			var orig = nodeEdges[oi];
			var from = itemOf(orig.Source);
			var to = itemOf(orig.Target);
			if (from == to || !scc.TryGetValue(from, out var c) || !scc.TryGetValue(to, out var c2) || c != c2 || !boxesIn.Contains(c))
				continue;
			if (rank.TryGetValue(orig.Source, out var r))
				leaves[from] = Math.Min(leaves.GetValueOrDefault(from, int.MaxValue), r);
		}

		int Key(string id) => leaves.GetValueOrDefault(id, int.MaxValue);

		static bool IsBox(string id) => id.StartsWith("\u0001sg:", StringComparison.Ordinal);

		bool Against(LayoutEdge e) => scc[e.Source] == scc[e.Target] && boxesIn.Contains(scc[e.Source]) && Key(e.Source) > Key(e.Target);

		// A single edge against the flow, in a cycle of three or more items, is the one that closes the loop (a bundle between two
		// boxes is not: it carries several node edges)
		var against = Enumerable.Range(0, edges.Count).Where(i => Against(edges[i])).ToList();
		var closing = against.Count == 1 && ids.Count(i => scc[i] == scc[edges[against[0]].Source]) >= 3 &&
			!(IsBox(edges[against[0]].Source) && IsBox(edges[against[0]].Target)) ? against[0] : -1;
		return (edges.Select(e => Against(e) ? e with { Source = e.Target, Target = e.Source } : e).ToList(), closing);
	}

	/// <summary>Items that reference each other (edges in both directions) are laid out in the direction that carries more edges.</summary>
	private static List<LayoutEdge> OrientByMajority(List<LayoutEdge> edges)
	{
		var counts = new Dictionary<(string, string), int>();
		foreach (var e in edges)
			counts[(e.Source, e.Target)] = counts.GetValueOrDefault((e.Source, e.Target)) + 1;
		return edges.Select(e =>
		{
			var forward = counts[(e.Source, e.Target)];
			var back = counts.GetValueOrDefault((e.Target, e.Source));
			return back > forward ? e with { Source = e.Target, Target = e.Source } : e;
		}).ToList();
	}

	private static Dictionary<string, int> GreedyOrder(List<string> ids, List<LayoutEdge> edges)
	{
		var outW = ids.ToDictionary(i => i, _ => 0, StringComparer.Ordinal);
		var inW = ids.ToDictionary(i => i, _ => 0, StringComparer.Ordinal);
		foreach (var e in edges)
		{
			outW[e.Source]++;
			inW[e.Target]++;
		}

		var remaining = ids.ToHashSet(StringComparer.Ordinal);
		var left = new List<string>();
		var right = new List<string>();

		void Remove(string id)
		{
			_ = remaining.Remove(id);
			foreach (var e in edges)
			{
				if (e.Source == id && remaining.Contains(e.Target))
					inW[e.Target]--;
				else if (e.Target == id && remaining.Contains(e.Source))
					outW[e.Source]--;
			}
		}

		while (remaining.Count > 0)
		{
			var sink = ids.FirstOrDefault(i => remaining.Contains(i) && outW[i] <= 0);
			if (sink is not null)
			{
				right.Add(sink);
				Remove(sink);
				continue;
			}

			var source = ids.FirstOrDefault(i => remaining.Contains(i) && inW[i] <= 0);
			if (source is not null)
			{
				left.Add(source);
				Remove(source);
				continue;
			}

			var pick = ids.Where(remaining.Contains).OrderByDescending(i => outW[i] - inW[i]).First();
			left.Add(pick);
			Remove(pick);
		}

		right.Reverse();
		var pos = new Dictionary<string, int>(StringComparer.Ordinal);
		foreach (var id in left.Concat(right))
			pos[id] = pos.Count;
		return pos;
	}

	private static Dictionary<string, int> StronglyConnected(List<string> ids, List<LayoutEdge> edges)
	{
		var adj = ids.ToDictionary(i => i, _ => new List<string>(), StringComparer.Ordinal);
		foreach (var e in edges)
			adj[e.Source].Add(e.Target);

		var index = new Dictionary<string, int>(StringComparer.Ordinal);
		var low = new Dictionary<string, int>(StringComparer.Ordinal);
		var onStack = new HashSet<string>(StringComparer.Ordinal);
		var stack = new Stack<string>();
		var comp = new Dictionary<string, int>(StringComparer.Ordinal);
		var counter = 0;
		var compId = 0;

		void Visit(string v)
		{
			index[v] = low[v] = counter++;
			stack.Push(v);
			_ = onStack.Add(v);
			foreach (var w in adj[v])
			{
				if (!index.TryGetValue(w, out var iw))
				{
					Visit(w);
					low[v] = Math.Min(low[v], low[w]);
				}
				else if (onStack.Contains(w))
				{
					low[v] = Math.Min(low[v], iw);
				}
			}

			if (low[v] != index[v])
				return;
			string x;
			do
			{
				x = stack.Pop();
				_ = onStack.Remove(x);
				comp[x] = compId;
			}
			while (x != v);
			compId++;
		}

		foreach (var id in ids)
		{
			if (!index.ContainsKey(id))
				Visit(id);
		}
		return comp;
	}

	// Where the flow runs sideways, lines meet a box on its short sides. A box with several on one side grows about its centre
	// to keep them apart, as far as the free space around it allows, so nothing else moves. Only a plain rectangle grows: other
	// outlines would change their look.
	private static void GrowForPorts(Placed root, LayoutGraph input, HashSet<string> moved)
	{
		const double pitch = 14, clear = 16, inside = 8, title = 28;
		var groups = new List<GroupRect>();
		var open = new Stack<GroupRect>(root.Groups);
		while (open.Count > 0)
		{
			var g = open.Pop();
			groups.Add(g);
			foreach (var c in g.Children)
				open.Push(c);
		}

		foreach (var node in input.Nodes.Where(n => n.Outline == default))
		{
			if (!root.Nodes.TryGetValue(node.Id, out var r))
				continue;
			var most = Math.Max(
				input.Edges.Count(e => e.Source == node.Id && e.Target != node.Id),
				input.Edges.Count(e => e.Target == node.Id && e.Source != node.Id)
			);
			var grow = most >= 3 ? (((most + 1) * pitch) - r.H) / 2 : 0;
			if (grow <= 0)
				continue;

			foreach (var (id, o) in root.Nodes)
			{
				if (id == node.Id || o.X >= r.X + r.W || o.X + o.W <= r.X)
					continue;
				var free = o.Y >= r.Y + r.H ? o.Y - (r.Y + r.H) : r.Y - (o.Y + o.H);
				grow = Math.Min(grow, free - clear);
			}

			foreach (var g in groups.Where(g => r.X >= g.X && r.X + r.W <= g.X + g.W && r.Y >= g.Y && r.Y + r.H <= g.Y + g.H))
				grow = Math.Min(grow, Math.Min(r.Y - g.Y - title - inside, g.Y + g.H - (r.Y + r.H) - inside));

			if (grow < 1)
				continue;
			root.Nodes[node.Id] = (r.X, r.Y - grow, r.W, r.H + (2 * grow));
			// lines placed for the old height are routed afresh, so that their ends spread over the new one
			_ = moved.Add(node.Id);
		}
	}

	// A gap between two ranks needs a lane for every line that turns in it. Where it is too narrow for that, everything beyond it
	// moves along the flow by the difference, which keeps every order and alignment as it was.
	private static void RoomForLanes(Placed root, LayoutGraph input)
	{
		const double pitch = 12;
		var across = input.Direction is LayoutDirection.LR or LayoutDirection.RL;

		double Start((double X, double Y, double W, double H) r) => across ? r.X : r.Y;

		double End((double X, double Y, double W, double H) r) => across ? r.X + r.W : r.Y + r.H;

		double Centre((double X, double Y, double W, double H) r) => across ? r.Y + (r.H / 2) : r.X + (r.W / 2);

		var gaps = new List<(double From, double Extra)>();
		var reached = double.NaN;
		foreach (var r in root.Nodes.Values.OrderBy(Start))
		{
			if (Start(r) > reached)
			{
				var (from, to) = (reached, Start(r));
				var turning = input.Edges.Count(
					e => root.Nodes.TryGetValue(e.Source, out var a) && root.Nodes.TryGetValue(e.Target, out var b) && Math.Abs(Centre(a) - Centre(b)) > 1 &&
						((End(a) <= from + 0.5 && Start(b) >= to - 0.5) || (End(b) <= from + 0.5 && Start(a) >= to - 0.5))
				);
				var extra = ((turning + 1) * pitch) - (to - from);
				if (extra > 0)
					gaps.Add((from, extra));
			}

			reached = double.IsNaN(reached) ? End(r) : Math.Max(reached, End(r));
		}

		if (gaps.Count == 0)
			return;

		double Moved(double at) => at + gaps.Where(g => at > g.From + 0.5).Sum(g => g.Extra);

		(double X, double Y) Point(double x, double y) => across ? (Moved(x), y) : (x, Moved(y));

		foreach (var id in root.Nodes.Keys.ToList())
		{
			var r = root.Nodes[id];
			var (x, y) = Point(r.X, r.Y);
			root.Nodes[id] = (x, y, r.W, r.H);
		}

		void Stretch(GroupRect g)
		{
			var (x0, y0) = Point(g.X, g.Y);
			var (x1, y1) = Point(g.X + g.W, g.Y + g.H);
			(g.X, g.Y, g.W, g.H) = (x0, y0, x1 - x0, y1 - y0);
			foreach (var c in g.Children)
				Stretch(c);
		}

		foreach (var g in root.Groups)
			Stretch(g);

		foreach (var key in root.Hints.Keys.ToList())
		{
			var (points, label) = root.Hints[key];
			root.Hints[key] =
				(points.Select(p => Point(p.X, p.Y)).Select(p => new LayoutPoint(p.X, p.Y)).ToList(), label is { } l
					? new LayoutPoint(Point(l.X, l.Y).X, Point(l.X, l.Y).Y)
					: null);
		}
	}

	/// <summary>Root placement from one flat layout of the whole graph (global ranks, no per-level layering). Boxes are fitted to their members.</summary>
	private static Placed FlatRoot(LayoutGraph input, LayoutOptions options)
	{
		var flatOptions = options with
		{
			Padding = 0,
			SeparateComponents = false,
			PortAwareLayout = false,
			BalancedPlacement = true,
			CrossingRestarts = Math.Max(options.CrossingRestarts, 16),
		};
		var flat = SugiyamaLayout.Compute(input, flatOptions);
		var placed = new Placed { Width = flat.Width, Height = flat.Height, };
		foreach (var n in flat.Nodes)
			placed.Nodes[n.Id] = (n.X, n.Y, n.Width, n.Height);
		for (var i = 0; i < input.Subgraphs.Count; i++)
			placed.Groups.Add(ToGroupRect(input.Subgraphs[i], flat.Groups[i]));
		return placed;
	}

	private static GroupRect ToGroupRect(LayoutSubgraph sg, LayoutGroupResult r)
	{
		var rect = new GroupRect(r.Id, r.Label, r.X, r.Y, r.Width, r.Height);
		foreach (var id in sg.NodeIds)
			_ = rect.NodeIds.Add(id);
		for (var i = 0; i < sg.Children.Count; i++)
		{
			var child = ToGroupRect(sg.Children[i], r.Children[i]);
			rect.Children.Add(child);
			foreach (var id in child.NodeIds)
				_ = rect.NodeIds.Add(id);
		}
		return rect;
	}

	private static GroupRect Shift(GroupRect g, double dx, double dy)
	{
		var s = new GroupRect(g.Id, g.Label, g.X + dx, g.Y + dy, g.W, g.H) { NodeIds = g.NodeIds };
		s.Children.AddRange(g.Children.Select(c => Shift(c, dx, dy)));
		return s;
	}

	private static int ComponentsPerRow(List<LayoutNode> nodes, List<LayoutEdge> edges)
	{
		var parent = nodes.ToDictionary(n => n.Id, n => n.Id, StringComparer.Ordinal);

		string Find(string id)
		{
			while (parent[id] != id)
			{
				parent[id] = parent[parent[id]];
				id = parent[id];
			}
			return id;
		}

		foreach (var e in edges)
		{
			if (parent.ContainsKey(e.Source) && parent.ContainsKey(e.Target))
				parent[Find(e.Source)] = Find(e.Target);
		}

		var count = nodes.Select(n => Find(n.Id)).Distinct().Count();
		return count <= 6 ? count : (int)Math.Ceiling(Math.Sqrt(count));
	}
}
