namespace Sugiyama.Internal;

/// <summary>
/// Subgraph membership and border nodes for <see cref="CompoundLayoutMode.Flat"/> (dagre's add-border-segments): a left and a right
/// border node per subgraph and layer keep each subgraph one block in every layer it spans.
/// </summary>
internal static class SubgraphBorders
{
	/// <summary>Subgraph path (outermost first) of each real node. The deepest subgraph that lists a node wins.</summary>
	internal static int[][] BuildNodeGroupPaths(LayoutGraph input, GraphBuffer buf)
	{
		var index = new Dictionary<string, int>(buf.RealNodeCount);
		for (var i = 0; i < buf.RealNodeCount; i++)
			index[buf.NodeIds[i]] = i;

		var paths = new int[buf.RealNodeCount][];
		for (var i = 0; i < paths.Length; i++)
			paths[i] = [];
		var next = 0;

		void Walk(LayoutSubgraph sg, List<int> prefix)
		{
			var path = new List<int>(prefix) { next++ };
			foreach (var nodeId in sg.NodeIds)
			{
				if (index.TryGetValue(nodeId, out var idx) && paths[idx].Length < path.Count)
					paths[idx] = [.. path];
			}
			foreach (var child in sg.Children)
				Walk(child, path);
		}

		foreach (var sg in input.Subgraphs)
			Walk(sg, []);
		return paths;
	}

	/// <summary>
	/// Adds a left and a right border node per subgraph and layer, from the first to the last layer of its members, and chains
	/// each side across the layers. Border chains get an original index past the input edges, so routing never sees them.
	/// </summary>
	internal static void AddBorderNodes(GraphBuffer buf, LayoutGraph input)
	{
		if (buf.NodeGroupPath is null)
			return;

		var minLayer = new Dictionary<int, int>();
		var maxLayer = new Dictionary<int, int>();
		var pathOf = new Dictionary<int, int[]>();
		for (var n = 0; n < buf.RealNodeCount; n++)
		{
			var path = buf.NodeGroupPath[n];
			for (var d = 0; d < path.Length; d++)
			{
				var g = path[d];
				var layer = buf.Layers[n];
				minLayer[g] = Math.Min(minLayer.GetValueOrDefault(g, int.MaxValue), layer);
				maxLayer[g] = Math.Max(maxLayer.GetValueOrDefault(g, int.MinValue), layer);
				_ = pathOf.TryAdd(g, path.Take(d + 1).ToArray());
			}
		}

		buf.BorderNodes ??= [];
		var chainIndex = input.Edges.Count;
		foreach (var g in minLayer.Keys.OrderBy(k => k))
		{
			var lastLeft = -1;
			var lastRight = -1;
			for (var layer = minLayer[g]; layer <= maxLayer[g]; layer++)
			{
				foreach (var side in new[] { -1, 1 })
				{
					var v = buf.AddVirtualNode();
					buf.Layers[v] = layer;
					buf.BorderNodes[v] = (pathOf[g], side);
					var prev = side < 0 ? lastLeft : lastRight;
					if (prev >= 0)
						buf.Edges.Add(new GraphEdge(prev, v, chainIndex, IsVirtual: true));
					if (side < 0)
						lastLeft = v;
					else
						lastRight = v;
				}
			}
		}

		buf.RebuildAdjacency();
		LayerAssigner.BuildLayerArrays(buf);
	}

	/// <summary>Removes the border chains once the coordinates are set, so the edge routers see only the input edges.</summary>
	internal static void RemoveBorderEdges(GraphBuffer buf, LayoutGraph input)
	{
		if (buf.BorderNodes is null)
			return;
		_ = buf.Edges.RemoveAll(e => e.OriginalIndex >= input.Edges.Count);
		buf.RebuildAdjacency();
	}
}
