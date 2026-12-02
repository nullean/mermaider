namespace Sugiyama.Internal;

/// <summary>
/// Crossing minimisation for <see cref="CompoundLayoutMode.Flat"/>: dagre's sort-subgraph with add-subgraph-constraints. Each
/// subgraph stays one block in its layer, and a sibling subgraph that is left of another stays left of it in every layer of the
/// sweep. Used only when <see cref="GraphBuffer.NodeGroupPath"/> is set.
/// </summary>
internal static class SubgraphOrdering
{
	/// <summary>Pull that places a left border at the far left of its layer and a right border at the far right.</summary>
	private const double BorderPull = 1e9;

	/// <summary>
	/// Orders one layer: inside each group, items by barycentre, but a sibling group that the constraint graph puts before another
	/// stays before it. The constraints come from the layers already sorted in the same sweep.
	/// </summary>
	internal static void Sort(GraphBuffer graph, int[] nodes, double[] barycenters)
	{
		var output = new List<int>(nodes.Length);
		SortLevel(graph, nodes.ToList(), 0, barycenters, output);
		for (var i = 0; i < nodes.Length; i++)
			nodes[i] = output[i];
		AddSubgraphConstraints(graph, output);
	}

	/// <summary>Subgraph path of a node: the real group path, or the path of the group whose border it is. Empty otherwise.</summary>
	private static int[] GroupPathOf(GraphBuffer graph, int n)
	{
		if (n < graph.RealNodeCount)
			return graph.NodeGroupPath![n];
		return graph.BorderNodes is { } borders && borders.TryGetValue(n, out var border) ? border.Path : [];
	}

	private static bool IsBorder(GraphBuffer graph, int n) => graph.BorderNodes is { } borders && borders.ContainsKey(n);

	/// <summary>
	/// Orders the members of one group (at depth 0, the whole layer) and appends them to <paramref name="output"/>. A border node
	/// sits at the left or right end of its group. Group barycentres use the real members only.
	/// </summary>
	private static void SortLevel(GraphBuffer graph, List<int> members, int depth, double[] barycenters, List<int> output)
	{
		var groups = new Dictionary<int, List<int>>();
		var leaves = new List<int>();
		foreach (var n in members)
		{
			var p = GroupPathOf(graph, n);
			if (depth < p.Length)
			{
				if (!groups.TryGetValue(p[depth], out var list))
				{
					list = [];
					groups[p[depth]] = list;
				}
				list.Add(n);
			}
			else
			{
				leaves.Add(n);
			}
		}

		// Entries: a node is keyed by its ordinal (>= 0), a group by -(group + 1).
		var bary = new Dictionary<int, double>();
		foreach (var leaf in leaves)
			bary[leaf] = IsBorder(graph, leaf) ? graph.BorderNodes![leaf].Side * BorderPull : barycenters[leaf];
		foreach (var (g, list) in groups)
		{
			var real = list.Where(m => !IsBorder(graph, m)).ToList();
			bary[-(g + 1)] = (real.Count > 0 ? real : list).Average(m => barycenters[m]);
		}

		var order = graph.GroupOrder!;
		var remaining = new HashSet<int>(bary.Keys);
		while (remaining.Count > 0)
		{
			// The lowest barycentre among the entries that no other remaining entry must precede.
			var pick = int.MinValue;
			var pickBary = double.MaxValue;
			var found = false;
			foreach (var k in remaining)
			{
				var blocked = remaining.Any(r => r != k && order.TryGetValue(r, out var after) && after.Contains(k));
				if (blocked || (found && !(bary[k] < pickBary || (bary[k] == pickBary && k < pick))))
					continue;
				pick = k;
				pickBary = bary[k];
				found = true;
			}

			if (!found)
			{
				// A cycle in the constraint graph: fall back to barycentre order alone.
				foreach (var k in remaining)
				{
					if (!found || bary[k] < pickBary)
					{
						pick = k;
						pickBary = bary[k];
						found = true;
					}
				}
			}

			_ = remaining.Remove(pick);
			if (pick >= 0)
				output.Add(pick);
			else
				SortLevel(graph, groups[-pick - 1], depth + 1, barycenters, output);
		}
	}

	/// <summary>
	/// Dagre's add-subgraph-constraints: walking the sorted layer, the first time two sibling groups change order, the left one
	/// is recorded as "must stay left" for the rest of the sweep.
	/// </summary>
	private static void AddSubgraphConstraints(GraphBuffer graph, List<int> layerOrder)
	{
		var last = new Dictionary<int, int>(); // parent key (int.MinValue for the layer) -> last child key seen
		foreach (var n in layerOrder)
		{
			var p = GroupPathOf(graph, n);
			if (p.Length == 0)
				continue;

			var chain = new int[p.Length]; // outermost first
			for (var d = 0; d < chain.Length; d++)
				chain[d] = -(p[d] + 1);

			for (var i = chain.Length - 1; i >= 0; i--) // innermost first, as dagre walks up from the node
			{
				var child = chain[i];
				var parent = i > 0 ? chain[i - 1] : int.MinValue;
				var hasPrev = last.TryGetValue(parent, out var prevChild);
				last[parent] = child;
				if (!hasPrev || prevChild == child)
					continue;

				if (!graph.GroupOrder!.TryGetValue(prevChild, out var after))
				{
					after = [];
					graph.GroupOrder[prevChild] = after;
				}

				_ = after.Add(child);
				break;
			}
		}
	}
}
