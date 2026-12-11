using AwesomeAssertions;
using Mermaider.Models;
using Mermaider.Tests.Snapshots.LayoutSkeleton;

namespace Mermaider.Tests;

public class PortMetricTests
{
	private static PositionedNode Box(string id, double x, double y, double w = 100, double h = 40) =>
		new() { Id = id, Label = id, Shape = NodeShape.Rectangle, X = x, Y = y, Width = w, Height = h, };

	private static PositionedEdge Line(string from, string to, params (double X, double Y)[] pts) =>
		new()
		{
			Source = from,
			Target = to,
			Style = EdgeStyle.Solid,
			HasArrowStart = false,
			HasArrowEnd = true,
			Points = pts.Select(p => new Point(p.X, p.Y)).ToList(),
		};

	private static PositionedGraph Graph(PositionedNode[] nodes, PositionedEdge[] edges) =>
		new() { Width = 500, Height = 500, Nodes = nodes, Edges = edges, Groups = [], };

	[Test]
	public void A_lone_port_in_the_middle_is_on_its_slot()
	{
		var g = Graph([Box("a", 0, 0), Box("b", 0, 100)], [Line("a", "b", (50, 40), (50, 100))]);
		PortMetric.Measure(g).Should().Be(new PortMetric.Result(2, 0, 0));
	}

	[Test]
	public void A_lone_port_near_the_corner_is_a_miss()
	{
		var g = Graph([Box("a", 0, 0), Box("b", 0, 100)], [Line("a", "b", (90, 40), (90, 100))]);
		PortMetric.Measure(g).Misses.Should().Be(2);
	}

	[Test]
	public void Several_ports_belong_at_equal_spacing()
	{
		// 3 ports on a 120px side sit at 30, 60 and 90; each target is centred on its own port
		var nodes = new[] { Box("a", 0, 0, 120), Box("x", 0, 100, 60), Box("y", 30, 160, 60), Box("z", 60, 220, 60) };
		var even = Graph(nodes, [Line("a", "x", (30, 40), (30, 100)), Line("a", "y", (60, 40), (60, 160)), Line("a", "z", (90, 40), (90, 220))]);
		PortMetric.Measure(even).Should().Be(new PortMetric.Result(6, 0, 0));
		var crowded = Graph(nodes, [Line("a", "x", (50, 40), (50, 100)), Line("a", "y", (60, 40), (60, 160)), Line("a", "z", (70, 40), (70, 220))]);
		PortMetric.Measure(crowded).Misses.Should().BeGreaterThan(0);
	}

	[Test]
	public void Edges_that_share_a_port_count_it_once()
	{
		var g = Graph(
			[Box("a", 0, 0), Box("b", 0, 100), Box("c", 100, 100)],
			[Line("a", "b", (50, 40), (50, 100)), Line("a", "c", (50, 40), (50, 70), (150, 70), (150, 100))]
		);
		// a's bottom has one port; b's top and c's top have one each
		PortMetric.Measure(g).Ports.Should().Be(3);
	}

	[Test]
	public void A_port_moved_to_make_a_line_straight_is_not_a_miss()
	{
		// a's port is on its slot, b's was moved 20px so the line is straight
		var g = Graph([Box("a", 0, 0), Box("b", 20, 100)], [Line("a", "b", (50, 40), (50, 100))]);
		PortMetric.Measure(g).Misses.Should().Be(0);
		// the same ports with a bend in the line are both judged
		var bent = Graph([Box("a", 0, 0), Box("b", 20, 100)], [Line("a", "b", (50, 40), (50, 70), (40, 70), (40, 100))]);
		PortMetric.Measure(bent).Misses.Should().Be(1);
	}
}
