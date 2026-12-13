using System.Globalization;
using System.Text.RegularExpressions;
using AwesomeAssertions;

namespace Mermaider.Tests;

/// <summary>
/// Subgraphs whose edges form a cycle only because their nodes were collapsed into boxes are ordered the way mermaid.js
/// orders them: by where the flow between the nodes goes, not by how many edges point each way between the boxes.
/// </summary>
public partial class SubgraphCycleOrderTests
{
	[GeneratedRegex("""<text [^>]*\by="(?<y>[\d.]+)"[^>]*>(?<label>[^<]+)</text>""", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
	private static partial Regex TextWithY();

	private static double TitleY(string svg, string label) =>
		TextWithY()
			.Matches(svg)
			.Where(m => m.Groups["label"].Value == label)
			.Select(m => double.Parse(m.Groups["y"].Value, CultureInfo.InvariantCulture))
			.First();

	// Three subgraphs that feed each other through different nodes: the nodes form a DAG, the boxes a cycle.
	// mermaid.js 12 stacks them APPS, SRV_A, SRV_B (nullean/mermaider#160).
	[Test]
	public void Boxes_in_a_cycle_that_the_nodes_do_not_share_follow_the_node_flow()
	{
		var svg = MermaidRenderer.RenderSvg(
			"""
			flowchart TB
			    subgraph SRV_A["Server A"]
			        subgraph SCH_A1["Schema A1"]
			            T1[T1]
			            T2[T2]
			        end
			        subgraph SCH_B1["Schema B1"]
			            S1[S1]
			            S2[S2]
			        end
			    end
			    subgraph SRV_B["Server B"]
			        subgraph SCH_A2["Schema A2"]
			            TW1[TW1]
			            PW1[PW1]
			        end
			        subgraph SCH_C2["Schema C2"]
			            E1[E1]
			            E2[E2]
			            E3[E3]
			        end
			        subgraph SCH_B2["Schema B2"]
			            SW[SW]
			        end
			    end
			    subgraph APPS["Applications"]
			        APP_X[X]
			        APP_Y[Y]
			        APP_W[W]
			        RPT_1[R1]
			        RPT_2[R2]
			    end
			    APP_X --> T1
			    APP_X --> T2
			    T1 --> S1
			    S1 --> S2
			    S2 --> TW1
			    APP_Y --> S1
			    TW1 --> PW1
			    PW1 --> E1
			    E1 --> SW
			    E2 --> SW
			    E3 --> SW
			    SW --> APP_W
			    TW1 --> RPT_1
			    E1 --> RPT_2
			    E3 --> RPT_2
			"""
		);

		var apps = TitleY(svg, "Applications");
		var serverA = TitleY(svg, "Server A");
		var serverB = TitleY(svg, "Server B");
		apps.Should().BeLessThan(serverA, "the applications start the flow");
		serverA.Should().BeLessThan(serverB, "Server A feeds Server B");
	}

	// The nodes cycle here too (internet, lb, app, nat, internet). The cycle is broken at its one weakest edge (nat -> internet),
	// which keeps the flow top to bottom: Public Subnet above Private Subnet, as mermaid.js draws it.
	[Test]
	public void Boxes_in_a_cycle_the_nodes_share_break_it_at_the_fewest_edges()
	{
		var svg = MermaidRenderer.RenderSvg(
			"""
			flowchart TB
			internet((Internet))
			subgraph cloud[Cloud VPC]
			  subgraph pub[Public Subnet]
			    lb([Load Balancer])
			    nat([NAT Gateway])
			  end
			  subgraph priv[Private Subnet]
			    app1[App Server 1]
			    app2[App Server 2]
			    db[(Database)]
			  end
			end
			internet --> lb
			lb --> app1 & app2
			app1 & app2 --> db
			app1 & app2 --> nat
			nat --> internet
			"""
		);

		TitleY(svg, "Public Subnet").Should().BeLessThan(TitleY(svg, "Private Subnet"));
	}
}
