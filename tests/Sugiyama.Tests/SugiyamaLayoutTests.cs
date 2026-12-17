using AwesomeAssertions;
using Sugiyama;

namespace Sugiyama.Tests;

public class SugiyamaLayoutTests
{
	[Test]
	public void Single_node_produces_valid_result()
	{
		var graph = new LayoutGraph(LayoutDirection.TD, [new LayoutNode("A", 100, 40)], [], []);

		var result = SugiyamaLayout.Compute(graph);

		result.Nodes.Should().HaveCount(1);
		result.Nodes[0].Id.Should().Be("A");
		result.Width.Should().BeGreaterThan(0);
		result.Height.Should().BeGreaterThan(0);
	}

	[Test]
	public void Two_nodes_one_edge_lays_out_vertically()
	{
		var graph = new LayoutGraph(LayoutDirection.TD, [new LayoutNode("A", 100, 40), new LayoutNode("B", 100, 40)], [new LayoutEdge("A", "B")], []);

		var result = SugiyamaLayout.Compute(graph);

		result.Nodes.Should().HaveCount(2);
		result.Edges.Should().HaveCount(1);

		var a = result.Nodes.First(n => n.Id == "A");
		var b = result.Nodes.First(n => n.Id == "B");
		a.Y.Should().BeLessThan(b.Y, "A should be above B in TD layout");
	}

	[Test]
	public void LR_direction_places_nodes_horizontally()
	{
		var graph = new LayoutGraph(LayoutDirection.LR, [new LayoutNode("A", 100, 40), new LayoutNode("B", 100, 40)], [new LayoutEdge("A", "B")], []);

		var result = SugiyamaLayout.Compute(graph);

		var a = result.Nodes.First(n => n.Id == "A");
		var b = result.Nodes.First(n => n.Id == "B");
		a.X.Should().BeLessThan(b.X, "A should be left of B in LR layout");
	}

	[Test]
	public void Diamond_graph_assigns_correct_layers()
	{
		var graph = new LayoutGraph(
			LayoutDirection.TD,
			[new LayoutNode("A", 80, 40), new LayoutNode("B", 80, 40), new LayoutNode("C", 80, 40), new LayoutNode("D", 80, 40),],
			[new LayoutEdge("A", "B"), new LayoutEdge("A", "C"), new LayoutEdge("B", "D"), new LayoutEdge("C", "D"),],
			[]
		);

		var result = SugiyamaLayout.Compute(graph);

		result.Nodes.Should().HaveCount(4);
		result.Edges.Should().HaveCount(4);

		var a = result.Nodes.First(n => n.Id == "A");
		var b = result.Nodes.First(n => n.Id == "B");
		var c = result.Nodes.First(n => n.Id == "C");
		var d = result.Nodes.First(n => n.Id == "D");

		a.Y.Should().BeLessThan(b.Y);
		a.Y.Should().BeLessThan(c.Y);
		b.Y.Should().BeLessThan(d.Y);
		c.Y.Should().BeLessThan(d.Y);
	}

	[Test]
	public void Cyclic_graph_does_not_throw()
	{
		var graph = new LayoutGraph(
			LayoutDirection.TD,
			[new LayoutNode("A", 80, 40), new LayoutNode("B", 80, 40), new LayoutNode("C", 80, 40),],
			[new LayoutEdge("A", "B"), new LayoutEdge("B", "C"), new LayoutEdge("C", "A"),],
			[]
		);

		var result = SugiyamaLayout.Compute(graph);

		result.Nodes.Should().HaveCount(3);
		result.Edges.Should().HaveCount(3);
		result.Width.Should().BeGreaterThan(0);
		result.Height.Should().BeGreaterThan(0);
	}

	[Test]
	public void Subgraph_bounds_are_computed()
	{
		var graph = new LayoutGraph(
			LayoutDirection.TD,
			[new LayoutNode("A", 80, 40), new LayoutNode("B", 80, 40), new LayoutNode("C", 80, 40),],
			[new LayoutEdge("A", "B"), new LayoutEdge("B", "C"),],
			[new LayoutSubgraph("sg1", "My Group", ["A", "B"], []),]
		);

		var result = SugiyamaLayout.Compute(graph);

		result.Groups.Should().HaveCount(1);
		var group = result.Groups[0];
		group.Id.Should().Be("sg1");
		group.Label.Should().Be("My Group");
		group.Width.Should().BeGreaterThan(0);
		group.Height.Should().BeGreaterThan(0);
	}

	[Test]
	public void Edge_points_are_not_empty()
	{
		var graph = new LayoutGraph(LayoutDirection.TD, [new LayoutNode("A", 100, 40), new LayoutNode("B", 100, 40)], [new LayoutEdge("A", "B")], []);

		var result = SugiyamaLayout.Compute(graph);

		result.Edges.Should().HaveCount(1);
		result.Edges[0].Points.Should().HaveCountGreaterThan(1);
	}

	[Test]
	public void Large_graph_completes_without_error()
	{
		var nodes = Enumerable.Range(0, 20).Select(i => new LayoutNode($"N{i}", 80, 40)).ToList();

		var edges = Enumerable.Range(0, 19).Select(i => new LayoutEdge($"N{i}", $"N{i + 1}")).ToList();

		var graph = new LayoutGraph(LayoutDirection.TD, nodes, edges, []);

		var result = SugiyamaLayout.Compute(graph);

		result.Nodes.Should().HaveCount(20);
		result.Edges.Should().HaveCount(19);
		result.Width.Should().BeGreaterThan(0);
		result.Height.Should().BeGreaterThan(0);
	}

	[Test]
	public void BT_direction_reverses_vertical_order()
	{
		var graph = new LayoutGraph(LayoutDirection.BT, [new LayoutNode("A", 100, 40), new LayoutNode("B", 100, 40)], [new LayoutEdge("A", "B")], []);

		var result = SugiyamaLayout.Compute(graph);

		var a = result.Nodes.First(n => n.Id == "A");
		var b = result.Nodes.First(n => n.Id == "B");
		a.Y.Should().BeGreaterThan(b.Y, "A should be below B in BT layout");
	}

	[Test]
	public void RL_direction_reverses_horizontal_order()
	{
		var graph = new LayoutGraph(LayoutDirection.RL, [new LayoutNode("A", 100, 40), new LayoutNode("B", 100, 40)], [new LayoutEdge("A", "B")], []);

		var result = SugiyamaLayout.Compute(graph);

		var a = result.Nodes.First(n => n.Id == "A");
		var b = result.Nodes.First(n => n.Id == "B");
		a.X.Should().BeGreaterThan(b.X, "A should be right of B in RL layout");
	}

	[Test]
	public void Disconnected_graph_handles_gracefully()
	{
		var graph = new LayoutGraph(
			LayoutDirection.TD,
			[new LayoutNode("A", 80, 40), new LayoutNode("B", 80, 40), new LayoutNode("C", 80, 40),],
			[new LayoutEdge("A", "B")],
			[]
		);

		var result = SugiyamaLayout.Compute(graph);

		result.Nodes.Should().HaveCount(3);
		result.Edges.Should().HaveCount(1);
	}

	[Test]
	public void Custom_spacing_options_are_respected()
	{
		var graph = new LayoutGraph(LayoutDirection.TD, [new LayoutNode("A", 80, 40), new LayoutNode("B", 80, 40)], [new LayoutEdge("A", "B")], []);

		var tight = SugiyamaLayout.Compute(graph, new LayoutOptions { NodeSpacing = 10, LayerSpacing = 20 });
		var wide = SugiyamaLayout.Compute(graph, new LayoutOptions { NodeSpacing = 100, LayerSpacing = 200 });

		wide.Height.Should().BeGreaterThan(tight.Height, "wider spacing should produce larger output");
	}

	// ====================================================================
	// Self-loop / cycle regression tests (issue #49)
	// ====================================================================

	// ====================================================================
	// Fan-out layout regression tests (issue #3780 / #3841)
	// ====================================================================

	[Test]
	public void LR_fan_out_keeps_routing_allocations_bounded()
	{
		var targets = Enumerable.Range(1, 40).Select(i => $"Service{i}").ToArray();
		var nodes = targets.Prepend("API").Select(id => new LayoutNode(id, 80, 40)).ToArray();
		var edges = targets.Select(id => new LayoutEdge("API", id)).ToArray();
		var graph = new LayoutGraph(LayoutDirection.LR, nodes, edges, []);

		// Warm up the router before measuring a single synchronous layout.
		_ = HierarchicalLayout.Compute(graph, LayoutOptions.Default);
		var before = GC.GetAllocatedBytesForCurrentThread();
		var result = HierarchicalLayout.Compute(graph, LayoutOptions.Default);
		var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

		result.Edges.Should().HaveCount(edges.Length);
		allocated.Should().BeLessThan(16L * 1024 * 1024, "scoring crossings for 40 edges used to allocate over 250 MiB (#175)");
	}

	[Test]
	public void FanOut_children_on_same_side_edges_do_not_pass_through_sibling_nodes()
	{
		// Regression: VX has 2 children (AX, AU) that both land far left of VX
		// after layout (because layer 2 has 4 nodes and centering pushes VX right).
		// The EdgeRouter must NOT exit VX from its left side at center-Y — that
		// horizontal segment at layer-1 center-Y passes through the "O" sibling node.
		// Instead it must exit from VX's bottom center.
		var graph = new LayoutGraph(
			LayoutDirection.TD,
			[
				new LayoutNode("S", 240, 52),
				new LayoutNode("O", 150, 52),
				new LayoutNode("VX", 110, 52),
				new LayoutNode("VY", 110, 52),
				new LayoutNode("AX", 153, 52),
				new LayoutNode("AU", 157, 52),
				new LayoutNode("NG", 166, 52),
				new LayoutNode("AP", 181, 52),
			],
			[
				new LayoutEdge("S", "O"),
				new LayoutEdge("S", "VX"),
				new LayoutEdge("S", "VY"),
				new LayoutEdge("VX", "AX"),
				new LayoutEdge("VX", "AU"),
				new LayoutEdge("VY", "NG"),
				new LayoutEdge("VY", "AP"),
			],
			[]
		);

		var result = SugiyamaLayout.Compute(graph);

		var o = result.Nodes.First(n => n.Id == "O");
		var oRight = o.X + o.Width;
		var oBottom = o.Y + o.Height;

		// No edge point from VX's outgoing edges should lie inside O's bounding box.
		var vxEdges = result
			.Edges
			.Where(e => e.OriginalIndex is 3 or 4) // VX→AX, VX→AU
			.ToList();

		foreach (var edge in vxEdges)
		{
			foreach (var pt in edge.Points)
			{
				var insideX = pt.X > o.X && pt.X < oRight;
				var insideY = pt.Y > o.Y && pt.Y < oBottom;
				(insideX && insideY).Should().BeFalse(
					$"edge point ({pt.X:F1},{pt.Y:F1}) lies inside the 'other-events' node bounding box [{o.X:F1},{o.Y:F1},{oRight:F1},{oBottom:F1}]"
				);
			}
		}
	}

	[Test]
	public void Self_loop_with_outgoing_edge_does_not_stackoverflow()
	{
		// A-->A self-loop plus A-->B: previously caused infinite recursion
		// in ShiftForkDescendants via BuildRealOutgoing including the self-edge.
		var graph = new LayoutGraph(
			LayoutDirection.TD,
			[new LayoutNode("A", 100, 40), new LayoutNode("B", 100, 40)],
			[new LayoutEdge("A", "A"), new LayoutEdge("A", "B")],
			[]
		);

		var result = SugiyamaLayout.Compute(graph);

		result.Nodes.Should().HaveCount(2);
		result.Edges.Should().HaveCount(2, "self-loop edge is still present in the output");
	}

	[Test]
	public void Multiple_self_loops_do_not_stackoverflow()
	{
		// Mirrors the real-world firewall state machine from issue #49.
		var graph = new LayoutGraph(
			LayoutDirection.TD,
			[new LayoutNode("Start", 60, 30), new LayoutNode("Ready", 100, 40), new LayoutNode("Stopped", 100, 40),],
			[
				new LayoutEdge("Start", "Ready"),
				new LayoutEdge("Ready", "Ready"),
				new LayoutEdge("Ready", "Ready"),
				new LayoutEdge("Ready", "Ready"),
				new LayoutEdge("Ready", "Stopped"),
			],
			[]
		);

		var result = SugiyamaLayout.Compute(graph);

		result.Nodes.Should().HaveCount(3);
	}

	[Test]
	public void Two_node_cycle_does_not_stackoverflow()
	{
		// A-->B-->A: any directed cycle is a latent risk for ShiftForkDescendants
		// without a visited-set guard.
		var graph = new LayoutGraph(
			LayoutDirection.TD,
			[new LayoutNode("A", 100, 40), new LayoutNode("B", 100, 40)],
			[new LayoutEdge("A", "B"), new LayoutEdge("B", "A")],
			[]
		);

		var result = SugiyamaLayout.Compute(graph);

		result.Nodes.Should().HaveCount(2);
	}

	[Test]
	public void Self_loop_only_node_does_not_stackoverflow()
	{
		// A node with only a self-loop and no other edges.
		var graph = new LayoutGraph(LayoutDirection.TD, [new LayoutNode("A", 100, 40)], [new LayoutEdge("A", "A")], []);

		var result = SugiyamaLayout.Compute(graph);

		result.Nodes.Should().HaveCount(1);
		result.Edges.Should().HaveCount(1);
	}

	[Test]
	public void Lr_fan_out_labels_close_together_are_shifted_apart()
	{
		// A fans out to two siblings (B, C) at the same layer, packed close together, each
		// with a tall/wide label. ResolveOverlappingLabels runs in canonical (pre-transform)
		// space, so for an LR/RL result it has to compare label extents against the swapped
		// axis: without that swap, both labels land at the identical canonical-Y position and
		// are never recognized as needing to be pulled apart.
		var graph = new LayoutGraph(
			LayoutDirection.LR,
			[new LayoutNode("A", 100, 40), new LayoutNode("B", 100, 40), new LayoutNode("C", 100, 40)],
			[new LayoutEdge("A", "B", 60, 150), new LayoutEdge("A", "C", 60, 150)],
			[]
		);

		var result = SugiyamaLayout.Compute(graph, new LayoutOptions { NodeSpacing = 20, LayerSpacing = 200 });

		var labelB = result.Edges.Single(e => e.OriginalIndex == 0).LabelPosition!.Value;
		var labelC = result.Edges.Single(e => e.OriginalIndex == 1).LabelPosition!.Value;

		const double labelWidth = 60;
		const double labelHeight = 150;
		var overlapsX = Math.Abs(labelB.X - labelC.X) < labelWidth;
		var overlapsY = Math.Abs(labelB.Y - labelC.Y) < labelHeight;
		(overlapsX && overlapsY).Should().BeFalse("the two labels must not be shifted onto overlapping visual rects");
	}

	// ====================================================================
	// Negated-axis direction transform regression tests
	// ====================================================================

	private static LayoutGraph ThreeNodeChain(LayoutDirection direction) =>
		new(
			direction,
			// Deliberately unequal widths: a chain where every node is the same size can't
			// distinguish "mirrored correctly" from "mirrored using the wrong node's size".
			[
				new LayoutNode("A", 93.056, 52.8),
				new LayoutNode("B", 106.736, 52.8),
				new LayoutNode("C", 87.584, 52.8)
			],
			[new LayoutEdge("A", "B"), new LayoutEdge("B", "C")],
			[]
		);

	[Test]
	public void RL_total_width_mirrors_LR()
	{
		// DirectionTransform maps a node's canonical top-left corner straight through for
		// LR, but RL negates one axis — the corner with the smaller canonical coordinate
		// then has the *larger* visual one, so naively transforming just the stored corner
		// silently keeps the wrong corner as the node's emitted position. With nodes of
		// unequal width that shows up as the whole diagram being a different total width
		// depending on which node ends up "outermost", not just a left/right flip.
		var options = new LayoutOptions { Padding = 40, NodeSpacing = 56, LayerSpacing = 56 };
		var lr = SugiyamaLayout.Compute(ThreeNodeChain(LayoutDirection.LR), options);
		var rl = SugiyamaLayout.Compute(ThreeNodeChain(LayoutDirection.RL), options);

		rl.Width.Should().Be(lr.Width, "RL is a mirror image of LR and must occupy the same bounding box");
	}

	[Test]
	public void BT_edges_touch_their_node_boundaries()
	{
		// Same corner-selection bug as RL, on the axis BT negates: the edge point computed
		// by the router (in canonical space) is correct, but the node it should meet was
		// being placed one node-height away from it.
		var options = new LayoutOptions { Padding = 40, NodeSpacing = 56, LayerSpacing = 56 };
		var input = ThreeNodeChain(LayoutDirection.BT);
		var result = SugiyamaLayout.Compute(input, options);

		var nodesById = result.Nodes.ToDictionary(n => n.Id);
		foreach (var edge in result.Edges)
		{
			var inputEdge = input.Edges[edge.OriginalIndex];
			var source = nodesById[inputEdge.Source];
			var target = nodesById[inputEdge.Target];

			var startY = edge.Points[0].Y;
			var endY = edge.Points[^1].Y;

			var startOnSource = Math.Abs(startY - source.Y) < 0.5 || Math.Abs(startY - (source.Y + source.Height)) < 0.5;
			var endOnTarget = Math.Abs(endY - target.Y) < 0.5 || Math.Abs(endY - (target.Y + target.Height)) < 0.5;

			startOnSource.Should().BeTrue($"edge {inputEdge.Source}->{inputEdge.Target} should start on its source node's boundary, not {startY}");
			endOnTarget.Should().BeTrue($"edge {inputEdge.Source}->{inputEdge.Target} should end on its target node's boundary, not {endY}");
		}
	}

	// A self-loop (From == To) with an explicit MinLength > 1 — e.g. a flowchart `A ---->
	// A`-style long arrow onto itself — made EnforceMinLengths' convergence loop push the
	// node's own layer forever: "required" is always graph.Layers[node] + MinLength, which by
	// construction is always greater than the node's current layer, so the push-and-recheck
	// loop never reaches a fixed point. This diagram must complete (not hang) and must still
	// place the self-looping node at a valid, finite layer.
	[Test]
	[Timeout(5_000)]
	public void Self_loop_with_min_length_does_not_hang(CancellationToken ct)
	{
		var graph = new LayoutGraph(
			LayoutDirection.TD,
			[new LayoutNode("A", 100, 40), new LayoutNode("B", 100, 40)],
			[new LayoutEdge("A", "A", MinLength: 3), new LayoutEdge("A", "B"),],
			[]
		);

		var result = SugiyamaLayout.Compute(graph, new LayoutOptions { CancellationToken = ct });

		result.Nodes.Should().HaveCount(2);
		double.IsFinite(result.Nodes.First(n => n.Id == "A").Y).Should().BeTrue();
	}
}
