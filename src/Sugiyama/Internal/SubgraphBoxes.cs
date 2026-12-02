namespace Sugiyama.Internal;

/// <summary>
/// Box separation for <see cref="CompoundLayoutMode.Flat"/>: once the coordinates are set, the boxes of the top-level subgraphs
/// (with the padding and header they get after placement) must not overlap.
/// </summary>
internal static class SubgraphBoxes
{
	private const double Padding = 16.0;
	private const double Header = 28.0;
	private const double Clearance = 8.0;

	/// <summary>
	/// Vertical gap between sibling subgraphs at every nesting level. When two siblings share columns and overlap in height
	/// (the lower one's header and padding do not fit below the upper one), everything from the lower box down moves by the
	/// missing gap, so the layer order stays. Boxes side by side (no shared columns) are left alone: in the flat layout a subgraph
	/// can stand beside others over their whole height.
	/// </summary>
	internal static void FixYSpacing(GraphBuffer buf, LayoutGraph input)
	{
		var nodeIndex = new Dictionary<string, int>(buf.RealNodeCount);
		for (var i = 0; i < buf.RealNodeCount; i++)
			nodeIndex[buf.NodeIds[i]] = i;

		// Sibling sets: the top-level subgraphs, then the children of each subgraph.
		var siblingSets = new List<IReadOnlyList<LayoutSubgraph>> { input.Subgraphs };

		void Collect(LayoutSubgraph sg)
		{
			if (sg.Children.Count > 1)
				siblingSets.Add(sg.Children);
			foreach (var c in sg.Children)
				Collect(c);
		}

		foreach (var sg in input.Subgraphs)
			Collect(sg);

		for (var pass = 0; pass < 200; pass++)
		{
			var moved = false;
			foreach (var set in siblingSets)
			{
				var boxes = set.Select(sg => BoxOf(buf, sg, nodeIndex)).Where(b => b is not null).Select(b => b!.Value).ToList();
				for (var a = 0; a < boxes.Count && !moved; a++)
				{
					for (var b = 0; b < boxes.Count && !moved; b++)
					{
						var upper = boxes[a];
						var lower = boxes[b];
						if (a == b || upper.Top > lower.Top || (upper.Top == lower.Top && a > b))
							continue;
						var sharedColumns = Math.Min(upper.Right, lower.Right) - Math.Max(upper.Left, lower.Left) > 0;
						var missing = upper.Bottom + Clearance - lower.Top;
						// An upper box that reaches past the lower one stands beside it (a column): moving rows down cannot part them.
						if (!sharedColumns || missing <= 0 || upper.Bottom >= lower.Bottom)
							continue;

						// Move everything whose top is at or below the lower box's first row of members.
						var threshold = lower.Top + Padding + Header - 1;
						for (var n = 0; n < buf.NodeCount; n++)
						{
							if (buf.Y[n] >= threshold)
								buf.Y[n] += missing;
						}

						moved = true;
					}
				}

				if (moved)
					break;
			}

			if (!moved)
				break;
		}
	}

	/// <summary>
	/// Horizontal gap between top-level subgraphs, measured on whole boxes: two boxes that share rows keep the gap in every layer.
	/// Each pass moves everything at or right of the right-hand box by the missing gap, in all layers at once, then measures again.
	/// </summary>
	internal static void FixXSpacing(GraphBuffer buf, LayoutGraph input, Dictionary<int, string> nodeSubgraph)
	{
		var minGap = ((Padding + Header) * 2) + Clearance;
		var passes = 0;
		var moved = true;
		while (moved && passes++ < 4 * Math.Max(1, input.Subgraphs.Count))
		{
			moved = false;
			var boxes = new Dictionary<string, (double Left, double Right, double Top, double Bottom)>(StringComparer.Ordinal);
			foreach (var (node, sgId) in nodeSubgraph)
			{
				var box = (Left: buf.X[node], Right: buf.X[node] + buf.NodeWidths[node], Top: buf.Y[node], Bottom: buf.Y[node] + buf.NodeHeights[node]);
				boxes[sgId] = boxes.TryGetValue(sgId, out var b)
					? (Math.Min(b.Left, box.Left), Math.Max(b.Right, box.Right), Math.Min(b.Top, box.Top), Math.Max(b.Bottom, box.Bottom))
					: box;
			}

			var ordered = boxes.Values.OrderBy(b => b.Left).ToList();
			for (var i = 0; i < ordered.Count && !moved; i++)
			{
				for (var j = i + 1; j < ordered.Count && !moved; j++)
				{
					var a = ordered[i];
					var c = ordered[j];
					if (c.Top >= a.Bottom || a.Top >= c.Bottom)
						continue; // no shared rows
					var push = minGap - (c.Left - a.Right);
					if (push <= 0)
						continue;
					var threshold = c.Left - 0.5;
					for (var n = 0; n < buf.NodeCount; n++)
					{
						if (buf.X[n] >= threshold)
							buf.X[n] += push;
					}
					moved = true;
				}
			}
		}
	}

	/// <summary>
	/// Final pass on the boxes of the top-level subgraphs, in both axes. While two boxes overlap, the one further right or further
	/// down moves by the smaller of the two overlaps.
	/// </summary>
	internal static void Separate(GraphBuffer buf, LayoutGraph input)
	{
		var nodeIndex = new Dictionary<string, int>(buf.RealNodeCount);
		for (var i = 0; i < buf.RealNodeCount; i++)
			nodeIndex[buf.NodeIds[i]] = i;
		var subgraphs = input.Subgraphs.Where(sg => CollectMembers(sg, nodeIndex).Count > 0).ToList();
		var groups = subgraphs.Select(sg => CollectMembers(sg, nodeIndex)).ToList();

		for (var pass = 0; pass < 200; pass++)
		{
			var boxes = subgraphs.Select(sg => BoxOf(buf, sg, nodeIndex)!.Value).ToList();

			var moved = false;
			for (var a = 0; a < boxes.Count && !moved; a++)
			{
				for (var b = a + 1; b < boxes.Count && !moved; b++)
				{
					var p = boxes[a];
					var q = boxes[b];
					var ox = Math.Min(p.Right, q.Right) - Math.Max(p.Left, q.Left) + Clearance;
					var oy = Math.Min(p.Bottom, q.Bottom) - Math.Max(p.Top, q.Top) + Clearance;
					if (ox <= 0 || oy <= 0)
						continue;

					var (mover, dx, dy) = ox <= oy
						? (p.Left <= q.Left ? (groups[b], ox, 0.0) : (groups[a], ox, 0.0))
						: (p.Top <= q.Top ? (groups[b], 0.0, oy) : (groups[a], 0.0, oy));
					foreach (var n in mover)
					{
						buf.X[n] += dx;
						buf.Y[n] += dy;
					}

					moved = true;
				}
			}

			if (!moved)
				break;
		}
	}

	/// <summary>
	/// The box a subgraph is drawn with: its own nodes and its children's boxes, plus padding and header at every nesting level
	/// (as <c>SugiyamaLayout.ComputeGroup</c> builds it). Null when the subgraph has no placed node.
	/// </summary>
	private static (double Left, double Right, double Top, double Bottom)? BoxOf(GraphBuffer buf, LayoutSubgraph sg, Dictionary<string, int> nodeIndex)
	{
		var left = double.MaxValue;
		var right = double.MinValue;
		var top = double.MaxValue;
		var bottom = double.MinValue;
		foreach (var id in sg.NodeIds)
		{
			if (!nodeIndex.TryGetValue(id, out var n))
				continue;
			left = Math.Min(left, buf.X[n]);
			right = Math.Max(right, buf.X[n] + buf.NodeWidths[n]);
			top = Math.Min(top, buf.Y[n]);
			bottom = Math.Max(bottom, buf.Y[n] + buf.NodeHeights[n]);
		}

		foreach (var child in sg.Children)
		{
			if (BoxOf(buf, child, nodeIndex) is not { } c)
				continue;
			left = Math.Min(left, c.Left);
			right = Math.Max(right, c.Right);
			top = Math.Min(top, c.Top);
			bottom = Math.Max(bottom, c.Bottom);
		}

		return left == double.MaxValue ? null : (left - Padding, right + Padding, top - Padding - Header, bottom + Padding);
	}

	private static List<int> CollectMembers(LayoutSubgraph sg, Dictionary<string, int> nodeIndex)
	{
		var result = new List<int>();
		foreach (var id in sg.NodeIds)
		{
			if (nodeIndex.TryGetValue(id, out var i))
				result.Add(i);
		}

		foreach (var child in sg.Children)
			result.AddRange(CollectMembers(child, nodeIndex));
		return result.Distinct().ToList();
	}
}
