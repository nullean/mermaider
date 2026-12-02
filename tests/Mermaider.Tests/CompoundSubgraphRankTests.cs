using System.Globalization;
using System.Xml.Linq;
using AwesomeAssertions;
using Mermaider.Models;

namespace Mermaider.Tests;

/// <summary>
/// Flowchart nodes inside nested subgraphs with <c>layout: dagre</c>, checked against what mermaid-cli 12.3.0 (mermaid.js) draws
/// with the same option. The fixture is an anonymised copy of a real diagram with the same structure: 21 nodes, 24 edges,
/// 8 subgraphs (3 top-level, 5 nested), 19 edges that cross a subgraph border. Without the option the default layout must not
/// change.
/// </summary>
public class CompoundSubgraphRankTests
{
	private static readonly XNamespace Svg = "http://www.w3.org/2000/svg";

	private const string DagreFrontmatter = "---\nconfig:\n  layout: dagre\n---\n";

	private const string Fixture =
		"""
		flowchart TB
		    subgraph SRV_A["Server A (zone one)"]
		        subgraph SCH_A1["Schema A1"]
		            T1[("TABLE_A1_AGGREGATE<br/>TABLE")]
		            T2[("TABLE_A1_DESCRIPTION<br/>TABLE")]
		            T3[("TABLE_A1_PERIOD<br/>TABLE")]
		        end
		        subgraph SCH_B1["Schema B1"]
		            P1["PROC_B1_META<br/>PROCEDURE"]
		            P2["PROC_B1_AGGREGATE<br/>PROCEDURE"]
		            S1["SYN_A1_*<br/>SYNONYMS → A1"]
		            S2["SYN_B1_*<br/>SYNONYMS → SRV_B@LNK"]
		        end
		    end

		    subgraph SRV_B["Server B (zone two)"]
		        subgraph SCH_A2["Schema A2"]
		            TW1[("TABLE_A2_AGGREGATE<br/>TABLE")]
		            TW2[("TABLE_A2_PERIOD<br/>TABLE")]
		            PW1["PROC_A2_AGGREGATE<br/>PROCEDURE"]
		        end
		        subgraph SCH_C2["Schema C2"]
		            E1[("TABLE_C2_AGGREGATE<br/>TABLE")]
		            E2[("TABLE_C2_DESCRIPTION<br/>TABLE")]
		            E3[("VIEW_C2_*<br/>VIEWS")]
		            E4[("VIEW_C2_LEVELS<br/>VIEW")]
		        end
		        subgraph SCH_B2["Schema B2"]
		            SW["VIS_C2_*<br/>SYNONYMS → C2"]
		        end
		    end

		    subgraph APPS["Applications"]
		        APP_X["Application X<br/>(source)"]
		        APP_Y["Application Y<br/>(web)"]
		        APP_Z["Process Z<br/>(transfer)"]
		        APP_W["Portal W<br/>(website)"]
		        RPT_1["Reports<br/>(site one)"]
		        RPT_2["Reports<br/>(site two)"]
		    end

		    APP_X -->|"Step 1"| T1
		    APP_X --> T2
		    APP_X --> T3

		    T1 --> S1
		    S1 --> P1
		    S1 --> P2
		    P1 -->|"Step 3a"| S2
		    P2 -->|"Step 3b"| S2
		    S2 -->|"@SRV_B.LNK"| TW1
		    S2 -->|"@SRV_B.LNK"| TW2

		    APP_Y -->|"triggers"| P1
		    APP_Y -->|"triggers"| P2

		    TW1 --> PW1
		    PW1 -->|"Step 4"| E1

		    APP_Z -->|"triggers"| PW1

		    E1 --> SW
		    E2 --> SW
		    E3 --> SW
		    SW --> APP_W

		    TW1 --> RPT_1
		    TW2 --> RPT_1
		    E1 --> RPT_2
		    E3 --> RPT_2
		    E4 --> RPT_2
		""";

	/// <summary>
	/// Ordinal layers from mermaid-cli 12.3.0 with <c>layout: dagre</c> for <see cref="Fixture"/>: nodes on the same row share a
	/// layer, and a lower number is higher on the page.
	/// </summary>
	private static readonly IReadOnlyDictionary<string, int> DagreLayer = new Dictionary<string, int>
	{
		["APP_X"] = 0,
		["T1"] = 1,
		["T2"] = 1,
		["T3"] = 1,
		["S1"] = 2,
		["APP_Y"] = 2,
		["P1"] = 3,
		["P2"] = 3,
		["S2"] = 4,
		["TW1"] = 5,
		["TW2"] = 5,
		["APP_Z"] = 5,
		["PW1"] = 6,
		["RPT_1"] = 6,
		["E1"] = 7,
		["E2"] = 7,
		["E3"] = 7,
		["E4"] = 7,
		["SW"] = 8,
		["RPT_2"] = 8,
		["APP_W"] = 9,
	};

	private static readonly string[] AppNodes = ["APP_X", "APP_Y", "APP_Z", "APP_W", "RPT_1", "RPT_2"];

	[Test]
	public void Nodes_are_ordered_vertically_as_mermaid_js_dagre_orders_them()
	{
		var boxes = NodeBoxes(MermaidRenderer.RenderSvg(DagreFrontmatter + Fixture));

		var violations = new List<string>();
		foreach (var upper in DagreLayer.Keys)
		{
			foreach (var lower in DagreLayer.Keys)
			{
				if (DagreLayer[upper] < DagreLayer[lower] && boxes[upper].CentreY >= boxes[lower].CentreY)
				{
					violations.Add($"{upper} should be above {lower}");
				}
			}
		}

		violations.Count.Should().Be(0, $"mermaid's dagre layout places each layer above the next ones; inverted pairs: {string.Join("; ", violations)}");
	}

	[Test]
	public void Application_nodes_stand_in_a_column_beside_the_servers()
	{
		var boxes = NodeBoxes(MermaidRenderer.RenderSvg(DagreFrontmatter + Fixture));
		var apps = AppNodes.Select(id => boxes[id]).ToList();
		var servers = boxes.Where(kv => !AppNodes.Contains(kv.Key)).Select(kv => kv.Value).ToList();

		var left = apps.Max(b => b.Right) <= servers.Min(b => b.Left);
		var right = apps.Min(b => b.Left) >= servers.Max(b => b.Right);

		(left || right).Should().BeTrue("mermaid's dagre layout keeps the Applications subgraph as a column on one side of both servers");
	}

	/// <summary>Vertical centre of each layer of <see cref="DagreLayer"/> in mermaid-cli 12.3.0 with <c>layout: dagre</c>, in px.</summary>
	private static readonly double[] DagreLayerY = [66, 275, 464, 601, 748, 1018, 1177, 1386, 1574, 1740];

	/// <summary>Subgraphs of <see cref="Fixture"/> that share a parent (the first set is the top level).</summary>
	private static readonly string[][] SiblingSubgraphs = [["SRV_A", "SRV_B", "APPS"], ["SCH_A1", "SCH_B1"], ["SCH_A2", "SCH_C2", "SCH_B2"]];

	[Test]
	public void Sibling_subgraphs_do_not_overlap_with_dagre()
	{
		var boxes = SubgraphBoxes(MermaidRenderer.RenderSvg(DagreFrontmatter + Fixture));

		var overlaps = new List<string>();
		foreach (var set in SiblingSubgraphs)
		{
			for (var i = 0; i < set.Length; i++)
			{
				for (var j = i + 1; j < set.Length; j++)
				{
					var a = boxes[set[i]];
					var b = boxes[set[j]];
					var width = Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left);
					var height = Math.Min(a.Top + a.Height, b.Top + b.Height) - Math.Max(a.Top, b.Top);
					if (width > 0 && height > 0)
						overlaps.Add($"{set[i]} / {set[j]}: {width:0} x {height:0}");
				}
			}
		}

		overlaps.Should().BeEmpty("subgraphs with the same parent are drawn apart");
	}

	[Test]
	public void No_gap_between_layers_is_more_than_twice_the_mermaid_js_dagre_gap()
	{
		var boxes = NodeBoxes(MermaidRenderer.RenderSvg(DagreFrontmatter + Fixture));
		var layerY = Enumerable
			.Range(0, DagreLayerY.Length)
			.Select(layer => DagreLayer.Where(kv => kv.Value == layer).Average(kv => boxes[kv.Key].CentreY))
			.ToArray();

		var tooWide = new List<string>();
		for (var layer = 1; layer < layerY.Length; layer++)
		{
			var gap = layerY[layer] - layerY[layer - 1];
			var reference = DagreLayerY[layer] - DagreLayerY[layer - 1];
			if (gap > 2 * reference)
				tooWide.Add($"layer {layer - 1} to {layer}: {gap:0} px (mermaid.js {reference:0} px)");
		}

		tooWide.Should().BeEmpty("the layers keep about the spacing mermaid's dagre layout gives them");
	}

	[Test]
	public void Init_directive_and_render_options_select_dagre_as_the_frontmatter_does()
	{
		var expected = MermaidRenderer.RenderSvg(DagreFrontmatter + Fixture);

		MermaidRenderer.RenderSvg("%%{init: {\"layout\": \"dagre\"}}%%\n" + Fixture).Should().Be(expected);
		MermaidRenderer.RenderSvg(Fixture, new RenderOptions { Layout = DiagramLayout.Dagre }).Should().Be(expected);
	}

	[Test]
	public void Without_layout_option_application_nodes_share_one_row()
	{
		var boxes = NodeBoxes(MermaidRenderer.RenderSvg(Fixture));

		var rows = AppNodes.Select(id => Math.Round(boxes[id].CentreY)).Distinct().Count();

		rows.Should().Be(1, "the default layout lays out each subgraph as one block, and the Applications subgraph has no inner edges");
	}

	private sealed record Box(double Left, double Top, double Width, double Height)
	{
		public double Right => Left + Width;

		public double CentreY => Top + (Height / 2);
	}

	/// <summary>Box of each subgraph, by <c>data-id</c>, from the first rectangle of its group.</summary>
	private static Dictionary<string, Box> SubgraphBoxes(string svg)
	{
		var doc = XDocument.Parse(svg);
		var boxes = new Dictionary<string, Box>();
		foreach (var group in doc.Descendants(Svg + "g").Where(g => (string?)g.Attribute("class") == "subgraph"))
		{
			var rect = group.Elements(Svg + "rect").First();

			double Read(string name) => double.Parse((string)rect.Attribute(name)!, CultureInfo.InvariantCulture);

			boxes[(string)group.Attribute("data-id")!] = new Box(Read("x"), Read("y"), Read("width"), Read("height"));
		}

		return boxes;
	}

	/// <summary>Box of each node, by <c>data-id</c>, from the first rectangle of its group.</summary>
	private static Dictionary<string, Box> NodeBoxes(string svg)
	{
		var doc = XDocument.Parse(svg);
		var boxes = new Dictionary<string, Box>();
		foreach (var node in doc.Descendants(Svg + "g").Where(g => (string?)g.Attribute("class") == "node"))
		{
			var rect = node.Descendants(Svg + "rect").First();

			double Read(string name) => double.Parse((string)rect.Attribute(name)!, CultureInfo.InvariantCulture);

			boxes[(string)node.Attribute("data-id")!] = new Box(Read("x"), Read("y"), Read("width"), Read("height"));
		}

		return boxes;
	}
}
