using System.Globalization;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Mermaider.Examples;
using Mermaider.Layout;
using Mermaider.Models;
using Mermaider.Parsing;
using Mermaider.Tests.Snapshots.LayoutSkeleton;

namespace Mermaider.Tests;

/// <summary>Where edges leave and enter their boxes, and how they run next to each other.</summary>
public partial class EdgeRoutingTests
{
	private static PositionedGraph Layout(string source)
	{
		var (cleaned, _) = DiagramPreprocessor.Process(source);
		return LightweightLayoutEngine.Layout(FlowchartParser.Parse(MermaidRenderer.PreprocessLines(cleaned)));
	}

	private static PositionedNode Node(PositionedGraph g, string id) => g.Nodes.Single(n => n.Id == id);

	private static PositionedEdge Edge(PositionedGraph g, string from, string to) => g.Edges.Single(e => e.Source == from && e.Target == to);

	// by their source, not their category: flowcharts are filed under other headings too
	public static IEnumerable<string> FlowchartExamples() =>
		DiagramExamples
			.All
			.Where(
				e => DiagramPreprocessor.Process(e.Source).CleanedText.TrimStart() is var s &&
					(s.StartsWith("flowchart", StringComparison.Ordinal) || s.StartsWith("graph", StringComparison.Ordinal))
			)
			.Select(e => e.Slug);

	// A line leaves and enters a box square to its side: an end run that lies along the border reads as part of the box.
	[Test]
	[MethodDataSource(nameof(FlowchartExamples))]
	public void No_edge_runs_along_the_border_of_the_box_it_ends_at(string slug)
	{
		var g = Layout(DiagramExamples.All.Single(e => e.Slug == slug).Source);

		foreach (var edge in g.Edges)
		{
			foreach (var (id, a, b) in new[] { (edge.Source, edge.Points[0], edge.Points[1]), (edge.Target, edge.Points[^1], edge.Points[^2]) })
			{
				if (g.Nodes.SingleOrDefault(n => n.Id == id) is not { Shape: NodeShape.Rectangle } box)
					continue;
				var alongLevel = Math.Abs(a.Y - b.Y) < 0.5 && (Math.Abs(a.Y - box.Y) < 1 || Math.Abs(a.Y - box.Y - box.Height) < 1);
				var alongUpright = Math.Abs(a.X - b.X) < 0.5 && (Math.Abs(a.X - box.X) < 1 || Math.Abs(a.X - box.X - box.Width) < 1);
				(alongLevel || alongUpright).Should().BeFalse($"'{edge.Source}' to '{edge.Target}' must leave '{id}' square to its side");
			}
		}
	}

	// An edge that climbs from one group to a group above arrives through the bottom of its target rather than looping round the
	// outside of the drawing. It leaves through the side of its source that faces the run: one turn fewer than leaving the top.
	[Test]
	public void Upward_edge_between_groups_arrives_at_the_bottom_of_its_target()
	{
		var g = Layout(
			"""
			flowchart TB
			    subgraph Apps
			        X
			        R
			    end
			    subgraph Data
			        D1
			        D2
			    end
			    X --> D1
			    D1 --> D2
			    D2 --> R
			"""
		);

		var up = Edge(g, "D2", "R");
		var source = Node(g, "D2");
		var target = Node(g, "R");
		target.Y.Should().BeLessThan(source.Y, "the edge climbs");
		up.Points[0].Y.Should().BeApproximately(source.Y + (source.Height / 2), 1.5, "it leaves from the middle of a side of its source");
		up.Points.Count.Should().Be(3, "one turn takes it from that side up into its target");
		up.Points[^1].Y.Should().BeApproximately(target.Y + target.Height, 1.5, "it arrives through the bottom of its target");
		up.Points.Max(p => p.X).Should().BeLessThan(g.Width - 8, "it threads between the boxes, not round the outside of the drawing");
	}

	// The ports on one side are in the order that keeps the lines apart: a hub fanning into stacked groups crosses nothing.
	[Test]
	public void A_hub_fanning_into_groups_crosses_no_lines()
	{
		var g = Layout(
			"""
			flowchart TD
			    subgraph A [Team A]
			        A1
			        A2
			    end
			    subgraph B [Team B]
			        B1
			        B2
			    end
			    subgraph C [Team C]
			        C1
			        C2
			    end
			    Gateway --> A1 & A2 & B1 & B2 & C1 & C2
			    A1 --> B1
			    B2 --> C1
			"""
		);

		RouteMetric.Measure(g).Crossings.Should().Be(0);
	}

	// A straight line beats a centred port: ports leave the middle of their slot rather than put a kink in a line that can run straight.
	[Test]
	[Arguments("""
			erDiagram
			  USER ||--o{ POST : writes
			  USER ||--o{ COMMENT : writes
			  POST ||--o{ COMMENT : has
			  POST }o--o{ TAG : tagged
			  USER {
			    int id PK
			    string username UK
			    string email
			  }
			  POST {
			    int id PK
			    string title
			    text body
			    date published
			  }
			  COMMENT {
			    int id PK
			    text content
			    date created
			  }
			  TAG {
			    int id PK
			    string name UK
			  }
			""")]
	[Arguments("""
			classDiagram
			  class Shape {
			    <<interface>>
			    +area() double
			  }
			  class Drawable {
			    <<interface>>
			    +draw() void
			  }
			  class Circle {
			    +double radius
			    +area() double
			    +draw() void
			  }
			  Circle ..|> Shape
			  Circle --() Drawable
			""")]
	public void Lines_that_can_run_straight_do(string source)
	{
		var (cleaned, _) = DiagramPreprocessor.Process(source);
		var lines = MermaidRenderer.PreprocessLines(cleaned);

		var routes = cleaned.TrimStart().StartsWith("erDiagram", StringComparison.Ordinal)
			? LightweightErLayoutEngine.Layout(ErParser.Parse(lines)).Relationships.Select(e => e.Points)
			: LightweightClassLayoutEngine.Layout(ClassParser.Parse(lines)).Relationships.Select(e => e.Points);

		// a straight line has all its points in one column (a spare midpoint is not a turn)
		foreach (var points in routes)
			points.Select(p => Math.Round(p.X)).Distinct().Should().ContainSingle();
	}

	// A jog right at the end of a line, only to reach a centred port, is dropped: the port moves to the run.
	[Test]
	public void A_line_does_not_jog_at_its_end_to_reach_a_centred_port()
	{
		var g = Layout(
			"""
			flowchart TB
			    src[Source]
			    subgraph ingest[Ingest]
			        a1[Fetch] --> a2[Parse]
			    end
			    subgraph transform[Transform]
			        b1[Normalise] --> b2[Enrich]
			        subgraph inner[Validation]
			            v1[Schema] --> v2[Rules]
			        end
			        b1 --> v1
			        v2 --> b2
			    end
			    subgraph publish[Publish]
			        c1[Index] --> c2[Serve]
			    end
			    src --> a1
			    a2 --> b1
			    b2 --> c1
			    a2 -->|audit| c2
			"""
		);

		// count changes of direction, so a spare midpoint in a straight run is not a turn
		var turns = g.Edges.Sum(
			e => e
				.Points
				.Zip(e.Points.Skip(1))
				.Where(s => Math.Abs(s.First.X - s.Second.X) + Math.Abs(s.First.Y - s.Second.Y) > 0.5)
				.Select(s => Math.Abs(s.First.X - s.Second.X) < 0.5)
				.Aggregate((Turns: 0, Last: (bool?)null), (a, vertical) => (a.Turns + (a.Last is { } l && l != vertical ? 1 : 0), vertical))
				.Turns
		);

		turns.Should().BeLessThanOrEqualTo(16);
	}

	// A label sits mid-way along its line, between the boxes it connects: a neighbouring line steps aside to make room.
	[Test]
	public void A_label_is_not_pushed_into_a_corner_by_a_neighbouring_line()
	{
		var g = Layout(
			"""
			flowchart TB
			    subgraph prod[Producers]
			        p1[P1]
			        p2[P2]
			        p3[P3]
			    end
			    subgraph cons[Consumers]
			        c1[C1]
			        c2[C2]
			    end
			    p1 --> c1
			    p2 --> c1
			    p3 --> c2
			    c1 -->|ack| p1
			    c2 -->|ack| p3
			"""
		);

		var top = g.Groups.Single(x => x.Id == "prod");
		var bottom = g.Groups.Single(x => x.Id == "cons");
		foreach (var edge in g.Edges.Where(e => e.Label is not null))
			edge.LabelPosition!.Value.Y.Should().BeInRange(top.Y + top.Height, bottom.Y);
	}

	// Where one line passes over another it hops, so the crossing does not read as a junction.
	[Test]
	public void A_line_hops_over_the_line_it_crosses()
	{
		var crossing = MermaidRenderer.RenderSvg(
			"""
			flowchart LR
			    subgraph Reference["Reference data (config/)"]
			        Catalog["Products, versioning systems"]
			    end
			    subgraph Sources["Sources"]
			        Repo["Repositories (Git)"]
			    end
			    subgraph Authoring["Authoring (in each repository)"]
			        DocSet["Documentation sets"]
			        OpenApi["OpenAPI specs"]
			        Changelog["Changelog entries"]
			    end
			    subgraph Build["Build"]
			        Isolated["Isolated build"]
			        Assembler["Assembler build"]
			        Codex["Codex build"]
			    end
			    subgraph Outputs["Outputs"]
			        Site["HTML sites"]
			        Links["Link graph"]
			        SpecIndex["OpenAPI repository"]
			        Search["Search indices"]
			        Notes["Release note bundles"]
			    end
			    Catalog --> DocSet
			    Repo --> DocSet
			    Repo --> OpenApi
			    Repo --> Changelog
			    OpenApi -->|"published per version"| SpecIndex
			    OpenApi -.->|"api: local spec"| DocSet
			    DocSet -.->|"api: spec + repository"| SpecIndex
			    SpecIndex --> Isolated
			    SpecIndex --> Assembler
			    DocSet --> Isolated
			    DocSet --> Assembler
			    DocSet --> Codex
			    Isolated --> Links
			    Links --> Assembler
			    Links --> Codex
			    Assembler --> Site
			    Codex --> Site
			    Isolated --> Site
			    Assembler --> Search
			    Changelog --> Notes
			    Notes --> Site
			"""
		);
		var plain = MermaidRenderer.RenderSvg("flowchart TD\n  A --> B");

		crossing.Should().Contain(" A5,5 0 0 ");
		plain.Should().NotContain(" A5,5 0 0 ");
	}

	// An ER relationship between two entities that share a column runs straight, and a label on a long run sits near its middle.
	[Test]
	public void ER_relationships_run_straight_with_their_labels_mid_line()
	{
		var (cleaned, _) = DiagramPreprocessor.Process(
			"""
			erDiagram
			    Repository ||--o{ OpenApiSpec : "publishes, per branch"
			    OpenApiRepository ||--o{ OpenApiSpec : "org/repo/branch/spec"
			    OpenApiRepository ||--|| ApiVersionIndex : "index.json"
			    ApiDeclaration }o--|| OpenApiSpec : "repository + spec"
			    ApiDeclaration }o--|| Product : "product"
			    ApiDeclaration ||--o{ ApiSpecVersion : "renders"
			    ApiVersionIndex ||--o{ ApiSpecVersion : "org/repo, spec, moniker"
			    ApiSpecVersion ||--o{ ApiTagGroup : "x-tagGroups"
			    ApiTagGroup ||--o{ ApiTag : "tags"
			    ApiTag ||--o{ ApiEndpoint : "endpoints"
			    ApiEndpoint ||--|{ ApiOperation : "operations"
			    ApiSpecVersion ||--o{ ApiSchema : "components"
			    ApiSupplementalDoc }o--o| ApiOperation : "op-{operationId}"
			    ApiSupplementalDoc }o--o| ApiTag : "tag-{slug}"
			    ApiDeclaration ||--o{ ApiSupplementalDoc : "api/{key}/"
			    ApiOperation ||--o| DocumentationDocument : "search export"
			"""
		);
		var relationships = LightweightErLayoutEngine.Layout(ErParser.Parse(MermaidRenderer.PreprocessLines(cleaned))).Relationships;

		var declared = relationships.Single(r => r.Entity1 == "ApiDeclaration" && r.Entity2 == "ApiSupplementalDoc");
		declared.Points.Select(p => Math.Round(p.X)).Distinct().Should().ContainSingle();

		var operation = relationships.Single(r => r.Label == "op-{operationId}");
		operation.Points.Count.Should().Be(4);
		var ys = operation.Points.Select(p => p.Y).ToList();
		var label = operation.LabelPosition!.Value.Y;
		label.Should().BeInRange(ys.Min() + ((ys.Max() - ys.Min()) / 4), ys.Max() - ((ys.Max() - ys.Min()) / 4));
	}

	// A group's title makes way for a line coming down into the group: the title moves to the other end, or the group widens.
	[Test]
	public void A_line_into_a_group_runs_straight_past_its_title()
	{
		var narrow = Layout(
			"""
			flowchart TD
			    lb[Load balancer] --> web[Web]
			    subgraph app[Application]
			        web --> api[API]
			    end
			"""
		);
		var wide = Layout(
			"""
			flowchart TD
			    d[D] --> e[E]
			    subgraph bar[Bar SubGraph]
			        e
			        f[F]
			    end
			"""
		);

		foreach (var edge in new[] { narrow.Edges.Single(x => x.Source == "lb"), wide.Edges.Single(x => x.Source == "d") })
		{
			var points = edge.Points;
			points.Take(points.Count - 1).Select(p => Math.Round(p.X)).Distinct().Should().ContainSingle();
		}
	}

	// Past a box in the way, side to side is two turns; out of the bottom and into the top is four.
	[Test]
	public void A_line_that_skips_a_box_goes_side_to_side()
	{
		var g = Layout(
			"""
			flowchart TB
			    B
			    subgraph foo[Foo SubGraph]
			        C
			        D
			    end
			    B --> C
			    C --> D
			    B --> D
			"""
		);

		g.Edges.Single(e => e.Source == "B" && e.Target == "D").Points.Should().HaveCount(4);
	}

	[Test]
	public void An_ER_line_hops_over_the_line_it_crosses()
	{
		var svg = MermaidRenderer.RenderSvg(
			"""
			erDiagram
			    DocumentationSet ||--|| TableOfContents : "toc"
			    TableOfContents ||--o{ TocItem : "toc entries"
			    TocItem ||--o{ TocItem : "children"
			    NestedTocItem ||--|| TableOfContents : "toc.yml in folder"
			    FileItem }o--|| Page : "file"
			    FolderItem ||--o| IndexFileItem : "index"
			    CrossLinkItem }o--|| CrossLinkUri : "crosslink"
			    TocItem }o--o| Cta : "default_cta"
			    DocumentationSet ||--o{ Substitution : "subs"
			    DocumentationSet ||--o{ Cta : "cta"
			    DocumentationSet }o--o| Cta : "default_cta"
			    DocumentationSet ||--o{ CrossLinkDeclaration : "cross_links"
			    CrossLinkDeclaration }o--|| Repository : "repository name"
			    CrossLinkDeclaration }o--o| Registry : "registry:// prefix"
			    DocumentationSet ||--o{ Redirect : "redirects.yml"
			    DocumentationSet ||--o{ ApiDeclaration : "api"
			    ApiDeclaration }o--|| Product : "product"
			    DocumentationSet ||--o{ ReleaseNotesSubscription : "release_notes"
			    ReleaseNotesSubscription }o--|| Product : "product"
			    DocumentationSet }o--o{ Product : "products"
			    DocumentationSet }o--o| CodexGroup : "codex.group"
			    DocumentationSet ||--o{ FeatureToggle : "features"
			    DocumentationSet ||--o{ HintSuppression : "suppress"
			"""
		);

		svg.Should().Contain(" A5,5 0 0 ");
	}

	// Neighbours in one column connect with one straight line, through as many group headers as lie between them.
	[Test]
	public void Neighbours_in_nested_groups_connect_straight()
	{
		var g = Layout(
			"""
			flowchart TB
			    start([Start])
			    subgraph l1[Level 1]
			        n1[N1]
			        subgraph l2[Level 2]
			            n2[N2]
			            subgraph l3[Level 3]
			                n3[N3]
			                subgraph l4[Level 4]
			                    n4[N4]
			                end
			            end
			        end
			    end
			    done([Done])
			    start --> n1
			    n1 --> n2
			    n2 --> n3
			    n3 --> n4
			    n4 --> done
			    n1 --> done
			"""
		);

		g.Edges.Single(e => e.Source == "n3" && e.Target == "n4").Points.Select(p => Math.Round(p.X)).Distinct().Should().ContainSingle();
	}

	// Lines that leave one box do not cross each other on the way, whether or not one of them carries a label.
	[Test]
	public void Lines_leaving_one_box_do_not_cross_each_other()
	{
		var g = Layout(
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
			"""
		);

		var lines = g.Edges.Where(e => e.Source == "APP_X").ToList();
		var crossings = from a in lines
						from b in lines
						where a != b
						from i in Enumerable.Range(0, a.Points.Count - 1)
						from j in Enumerable.Range(0, b.Points.Count - 1)
						let level = (From: a.Points[i], To: a.Points[i + 1])
						let upright = (From: b.Points[j], To: b.Points[j + 1])
						where Math.Abs(level.From.Y - level.To.Y) < 0.5 && Math.Abs(upright.From.X - upright.To.X) < 0.5
						where upright.From.X > Math.Min(level.From.X, level.To.X) + 0.5 && upright.From.X < Math.Max(level.From.X, level.To.X) - 0.5
						where level.From.Y > Math.Min(upright.From.Y, upright.To.Y) + 0.5 && level.From.Y < Math.Max(upright.From.Y, upright.To.Y) - 0.5
						select (a.Target, b.Target);

		crossings.Should().BeEmpty();
	}

	// Lines that share the space between two columns stand apart in it instead of bunching.
	[Test]
	public void Lanes_between_two_columns_are_spread_out()
	{
		var g = Layout(
			"""
			flowchart LR
			    subgraph Reference["Reference data (config/)"]
			        Catalog["Products, versioning systems"]
			    end
			    subgraph Sources["Sources"]
			        Repo["Repositories (Git)"]
			    end
			    subgraph Authoring["Authoring (in each repository)"]
			        DocSet["Documentation sets"]
			        OpenApi["OpenAPI specs"]
			        Changelog["Changelog entries"]
			    end
			    subgraph Build["Build"]
			        Isolated["Isolated build"]
			        Assembler["Assembler build"]
			        Codex["Codex build"]
			    end
			    subgraph Outputs["Outputs"]
			        Site["HTML sites"]
			        Links["Link graph"]
			        SpecIndex["OpenAPI repository"]
			        Search["Search indices"]
			        Notes["Release note bundles"]
			    end
			    Catalog --> DocSet
			    Repo --> DocSet
			    Repo --> OpenApi
			    Repo --> Changelog
			    OpenApi -->|"published per version"| SpecIndex
			    OpenApi -.->|"api: local spec"| DocSet
			    DocSet -.->|"api: spec + repository"| SpecIndex
			    SpecIndex --> Isolated
			    SpecIndex --> Assembler
			    DocSet --> Isolated
			    DocSet --> Assembler
			    DocSet --> Codex
			    Isolated --> Links
			    Links --> Assembler
			    Links --> Codex
			    Assembler --> Site
			    Codex --> Site
			    Isolated --> Site
			    Assembler --> Search
			    Changelog --> Notes
			    Notes --> Site
			"""
		);

		var from = g.Nodes.Where(n => n.Id is "Isolated" or "Assembler" or "Codex").Max(n => n.X + n.Width);
		var to = g.Nodes.Where(n => n.Id is "Links" or "SpecIndex" or "Search" or "Notes").Min(n => n.X);
		var lanes = g
			.Edges
			.SelectMany(e => Enumerable.Range(1, Math.Max(0, e.Points.Count - 3)).Select(i => (A: e.Points[i], B: e.Points[i + 1])))
			.Where(r => Math.Abs(r.A.X - r.B.X) < 0.5 && r.A.X > from && r.A.X < to)
			.Select(r => (r.A.X, Top: Math.Min(r.A.Y, r.B.Y), Bottom: Math.Max(r.A.Y, r.B.Y)))
			.ToList();
		// only runs that pass alongside each other can crowd
		var apart = from a in lanes
					from b in lanes
					where b.X > a.X + 0.5 && Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Top, b.Top) > 6
					select b.X - a.X;

		lanes.Count.Should().BeGreaterThan(3);
		apart.Min().Should().BeGreaterThanOrEqualTo(15);
	}

	// A gap between two ranks grows to hold a lane for each line that turns in it.
	[Test]
	public void A_busy_gap_between_ranks_grows_to_hold_its_lanes()
	{
		var g = Layout(
			"""
			flowchart TB
			    user((User)) --> lb[Load balancer]
			    subgraph app[Application]
			        web[Web] --> api[API]
			        api --> jobs[Jobs]
			    end
			    subgraph store[Storage]
			        db[(Postgres)]
			        obj[(Objects)]
			    end
			    lb --> web
			    api --> db
			    jobs --> obj
			    jobs --> mail[Mailer]
			    mail --> user
			"""
		);

		var mail = g.Nodes.Single(n => n.Id == "mail");
		var db = g.Nodes.Single(n => n.Id == "db");

		(db.Y - (mail.Y + mail.Height)).Should().BeGreaterThanOrEqualTo(36);
	}

	// Flowing sideways, a box with many lines on one short side grows to keep them apart, about its own centre.
	[Test]
	public void A_box_with_many_lines_on_one_side_grows_taller()
	{
		var g = Layout(
			"""
			flowchart LR
			  A --> Hub
			  B --> Hub
			  C --> Hub
			  D --> Hub
			  Hub --> E
			"""
		);

		var hub = g.Nodes.Single(n => n.Id == "Hub");
		var ends = g.Edges.Where(e => e.Target == "Hub" && Math.Abs(e.Points[^1].X - hub.X) < 0.5).Select(e => e.Points[^1].Y).Order().ToList();

		hub.Height.Should().BeGreaterThanOrEqualTo(70);
		(hub.Y + (hub.Height / 2)).Should().BeApproximately(g.Nodes.Single(n => n.Id == "E").Y + (g.Nodes.Single(n => n.Id == "E").Height / 2), 0.5);
		ends.Zip(ends.Skip(1), (a, b) => b - a).Should().OnlyContain(d => d >= 12);
	}

	// Groups trade places or mirror, and a climbing line goes round by the sides, when that lets lines cross less.
	[Test]
	public void Neighbouring_groups_are_ordered_to_cross_less()
	{
		var g = Layout(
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
			"""
		);

		Crossings(g).Should().BeLessThanOrEqualTo(8);
	}

	// Sideways, groups stay in the order they were declared in: reordering them draws this one with many more crossings.
	[Test]
	public void A_sideways_diagram_keeps_the_order_of_its_groups()
	{
		var g = Layout(
			"""
			flowchart LR
			    subgraph Reference["Reference data (config/)"]
			        Catalog["Products, versioning systems"]
			    end
			    subgraph Sources["Sources"]
			        Repo["Repositories (Git)"]
			    end
			    subgraph Authoring["Authoring (in each repository)"]
			        DocSet["Documentation sets"]
			        OpenApi["OpenAPI specs"]
			        Changelog["Changelog entries"]
			    end
			    subgraph Build["Build"]
			        Isolated["Isolated build"]
			        Assembler["Assembler build"]
			        Codex["Codex build"]
			    end
			    subgraph Outputs["Outputs"]
			        Site["HTML sites"]
			        Links["Link graph"]
			        SpecIndex["OpenAPI repository"]
			        Search["Search indices"]
			        Notes["Release note bundles"]
			    end
			    Catalog --> DocSet
			    Repo --> DocSet
			    Repo --> OpenApi
			    Repo --> Changelog
			    OpenApi -->|"published per version"| SpecIndex
			    OpenApi -.->|"api: local spec"| DocSet
			    DocSet -.->|"api: spec + repository"| SpecIndex
			    SpecIndex --> Isolated
			    SpecIndex --> Assembler
			    DocSet --> Isolated
			    DocSet --> Assembler
			    DocSet --> Codex
			    Isolated --> Links
			    Links --> Assembler
			    Links --> Codex
			    Assembler --> Site
			    Codex --> Site
			    Isolated --> Site
			    Assembler --> Search
			    Changelog --> Notes
			    Notes --> Site
			"""
		);

		Crossings(g).Should().BeLessThanOrEqualTo(20);
	}

	private static int Crossings(PositionedGraph g)
	{
		var runs = g.Edges.SelectMany(e => e.Points.Zip(e.Points.Skip(1), (a, b) => (A: a, B: b))).ToList();
		var upright = runs.Where(r => Math.Abs(r.A.X - r.B.X) < 0.5).ToList();
		return runs.Where(r => Math.Abs(r.A.Y - r.B.Y) < 0.5).Sum(
			h => upright.Count(
				v => v.A.X > Math.Min(h.A.X, h.B.X) + 0.5 && v.A.X < Math.Max(h.A.X, h.B.X) - 0.5 && h.A.Y > Math.Min(v.A.Y, v.B.Y) + 0.5 && h.A.Y < Math.Max(
					v.A.Y,
					v.B.Y
				) - 0.5
			)
		);
	}

	// Edges that arrive together on one side spread apart instead of piling onto one point.
	[Test]
	public void Edges_arriving_on_one_side_do_not_share_a_port()
	{
		var g = Layout("""
			flowchart TB
			    A --> T
			    B --> T
			    C --> T
			""");

		var ports = new[] { "A", "B", "C" }.Select(s => Edge(g, s, "T").Points[^1].X).Order().ToList();
		for (var i = 1; i < ports.Count; i++)
			(ports[i] - ports[i - 1]).Should().BeGreaterThanOrEqualTo(12, "arrowheads must not overlap");
	}

	// Two edges never run on top of each other (closer than a few pixels, over a stretch) unless they share an end.
	[Test]
	public void Unrelated_edges_do_not_run_on_top_of_each_other()
	{
		var g = Layout(
			"""
			flowchart TB
			    subgraph G1
			        lb --> app1
			        lb --> app2
			    end
			    subgraph G2
			        app1 --> db
			        app2 --> db
			    end
			    app1 --> nat
			    nat --> lb
			"""
		);

		var segs = g.Edges.SelectMany(e => e.Points.Zip(e.Points.Skip(1), (a, b) => (Edge: e, A: a, B: b))).ToList();
		foreach (var s in segs)
		{
			foreach (var t in segs.Where(t => !ReferenceEquals(t.Edge, s.Edge) && t.Edge.Source != s.Edge.Source && t.Edge.Target != s.Edge.Target))
			{
				var horizontal = Math.Abs(s.A.Y - s.B.Y) < 0.6 && Math.Abs(t.A.Y - t.B.Y) < 0.6 && Math.Abs(s.A.Y - t.A.Y) < 7;
				var vertical = Math.Abs(s.A.X - s.B.X) < 0.6 && Math.Abs(t.A.X - t.B.X) < 0.6 && Math.Abs(s.A.X - t.A.X) < 7;
				if (!horizontal && !vertical)
					continue;
				var lo = horizontal ? Math.Max(Math.Min(s.A.X, s.B.X), Math.Min(t.A.X, t.B.X)) : Math.Max(Math.Min(s.A.Y, s.B.Y), Math.Min(t.A.Y, t.B.Y));
				var hi = horizontal ? Math.Min(Math.Max(s.A.X, s.B.X), Math.Max(t.A.X, t.B.X)) : Math.Min(Math.Max(s.A.Y, s.B.Y), Math.Max(t.A.Y, t.B.Y));
				(hi - lo).Should().BeLessThanOrEqualTo(6, $"{s.Edge.Source}->{s.Edge.Target} and {t.Edge.Source}->{t.Edge.Target} read as one line");
			}
		}
	}

	// With several edges on one side they sit at equal spacing: border | gap | port | gap | port | gap | border.
	[Test]
	public void Edges_share_a_side_at_equal_spacing()
	{
		var g = Layout(
			"""
			flowchart TB
			    A[A wide box with three edges leaving it] --> B
			    A --> C
			    A --> D
			"""
		);

		var a = Node(g, "A");
		var xs = new[] { "B", "C", "D" }.Select(t => Edge(g, "A", t).Points[0].X).OrderBy(x => x).ToList();
		for (var k = 0; k < 3; k++)
			xs[k].Should().BeApproximately(a.X + (a.Width * (k + 1) / 4), 0.6);
	}

	// The whole of a real diagram keeps to those slots; the scoreboard reports the same number for every diagram.
	[Test]
	public void No_port_in_a_mixed_diagram_is_off_its_slot()
	{
		var g = Layout(
			"""
			flowchart TB
			    user((User)) --> lb[Load balancer]
			    subgraph app[Application]
			        web[Web] --> api[API]
			        api --> jobs[Jobs]
			    end
			    subgraph store[Storage]
			        db[(Postgres)]
			        obj[(Objects)]
			    end
			    lb --> web
			    api --> db
			    jobs --> obj
			    jobs --> mail[Mailer]
			    mail --> user
			"""
		);

		PortMetric.Describe(g).Should().BeEmpty();
	}

	// A long ER edge rides the column of every layer it crosses. When its run can sit on its port's own x, it does not jog
	// sideways just before it arrives.
	[Test]
	public void A_long_er_edge_does_not_jog_before_its_target()
	{
		var (cleaned, _) = DiagramPreprocessor.Process(
			"""
			erDiagram
			    USER ||--o{ POST : writes
			    POST ||--o{ COMMENT : has
			    USER ||--o{ COMMENT : makes
			    POST }o--o{ TAG : tagged
			    COMMENT }o--o{ TAG : tagged
			"""
		);
		var g = LightweightErLayoutEngine.Layout(ErParser.Parse(MermaidRenderer.PreprocessLines(cleaned)));
		var bends = g.Relationships.Sum(e => e.Points.Count - 2);
		bends.Should().BeLessThanOrEqualTo(10, "long edges run straight onto their ports where they can");
	}

	// A line leaves its box and arrives at its target with a straight stretch before it turns, so the arrowhead and the corner have room.
	[Test]
	public void Lines_run_straight_for_a_while_before_they_turn()
	{
		var g = Layout("graph TD\n  A --> B & C\n  B & C --> D\n  C --> E");
		RouteMetric.Measure(g).ShortEnds.Should().Be(0);
	}

	// Two lines never share a channel: E->H and F->G cross, and each keeps a lane of its own.
	[Test]
	public void Crossing_fans_keep_separate_lanes()
	{
		var g = Layout("graph TD\n  E & F --> G & H");
		RouteMetric.Measure(g).Overlaps.Should().Be(0);
	}

	// A line that has to run sideways to reach its target leaves through the side of its source, with one turn, instead of dropping
	// out of the bottom, running along and dropping again.
	[Test]
	public void A_line_that_runs_sideways_leaves_through_the_side()
	{
		var g = Layout(
			"""
			flowchart TB
			    user((User)) --> lb[Load balancer]
			    subgraph app[Application]
			        web[Web] --> api[API]
			        api --> jobs[Jobs]
			    end
			    subgraph store[Storage]
			        db[(Postgres)]
			        obj[(Objects)]
			    end
			    lb --> web
			    api --> db
			    jobs --> obj
			    jobs --> mail[Mailer]
			    mail --> user
			"""
		);
		var jobs = Node(g, "jobs");
		var mail = Edge(g, "jobs", "mail");
		mail.Points.Count.Should().Be(3, "one turn");
		mail.Points[0].X.Should().BeApproximately(jobs.X + jobs.Width, 1.5, "it leaves through the right side of Jobs");
		mail.Points[0].Y.Should().BeApproximately(jobs.Y + (jobs.Height / 2), 1.5, "at the middle of that side");
	}

	private const string HubDiagram =
		"""
		flowchart TB
		    hub[Gateway]
		    subgraph a[Team A]
		        a1[A1]
		        a2[A2]
		    end
		    subgraph b[Team B]
		        b1[B1]
		        b2[B2]
		    end
		    subgraph c[Team C]
		        c1[C1]
		        c2[C2]
		    end
		    hub --> a1
		    hub --> a2
		    hub --> b1
		    hub --> b2
		    hub --> c1
		    hub --> c2
		    a1 --> b1
		    b2 --> c1
		""";

	// A node that sends edges past a subgraph does not sit above it: it moves aside, as mermaid.js places it, so those edges
	// do not have to run down the subgraph's border.
	[Test]
	public void A_hub_sits_beside_the_group_its_edges_pass()
	{
		var g = Layout(HubDiagram);
		var hub = Node(g, "hub");
		var teamA = g.Groups.Single(x => x.Id == "a");
		(hub.X >= teamA.X + teamA.Width || hub.X + hub.Width <= teamA.X).Should().BeTrue("the hub clears Team A across the flow");
	}

	// No line runs through a box it does not start or end at.
	[Test]
	public void No_line_runs_through_an_unrelated_box()
	{
		var g = Layout(HubDiagram);
		foreach (var e in g.Edges)
		{
			for (var i = 0; i + 1 < e.Points.Count; i++)
			{
				double x0 = Math.Min(e.Points[i].X, e.Points[i + 1].X), x1 = Math.Max(e.Points[i].X, e.Points[i + 1].X);
				double y0 = Math.Min(e.Points[i].Y, e.Points[i + 1].Y), y1 = Math.Max(e.Points[i].Y, e.Points[i + 1].Y);
				foreach (var n in g.Nodes.Where(n => n.Id != e.Source && n.Id != e.Target))
				{
					var hit = x1 > n.X + 1 && x0 < n.X + n.Width - 1 && y1 > n.Y + 1 && y0 < n.Y + n.Height - 1;
					hit.Should().BeFalse($"{e.Source}->{e.Target} must not cross {n.Id}");
				}
			}
		}
	}

	// Issue #191: the router leaves points of one run a rounding error apart, which must not tilt the line after a rounded corner.
	[Test]
	public void An_edge_stays_upright_after_a_rounded_corner()
	{
		var svg = MermaidRenderer.RenderSvg(
			"""
			graph TD
			    N0 --> N1
			    N0 --> N2
			    N0 --> N3
			    N0 --> N4
			    N0 --> N5
			    N0 --> N6
			    N0 --> N7
			    N0 --> N8
			    N9 --> N10
			    N9 --> N11
			    N12 --> N13
			    N12 --> N14
			    N1 --> N10
			    N1 --> N11
			    N10 --> N12
			    N10 --> N15
			    N2 --> N16
			    N2 --> N17
			    N11 --> N13
			    N11 --> N14
			    N7 --> N9
			    N7 --> N18
			"""
		);

		SlantedRuns(svg).Should().BeEmpty();
	}

	[Test]
	public void An_ER_line_stays_upright_after_a_rounded_corner()
	{
		var svg = MermaidRenderer.RenderSvg(
			"""
			erDiagram
			    N1 ||--o{ N5 : x
			    N4 ||--o{ N5 : x
			    N7 ||--o{ N8 : x
			    N3 ||--o{ N8 : x
			    N1 ||--o{ N3 : x
			    N6 ||--o{ N8 : x
			    N2 ||--o{ N3 : x
			    N0 ||--o{ N1 : x
			    N6 ||--o{ N7 : x
			    N2 ||--o{ N6 : x
			"""
		);

		SlantedRuns(svg).Should().BeEmpty();
	}

	/// <summary>The straight runs of every drawn edge that are neither level nor upright.</summary>
	private static List<string> SlantedRuns(string svg)
	{
		var slanted = new List<string>();
		foreach (Match path in EdgePath().Matches(svg))
		{
			double x = 0, y = 0;
			foreach (Match command in PathCommand().Matches(path.Groups[1].Value))
			{
				var numbers = command.Groups[2].Value.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries);
				var toX = double.Parse(numbers[^2], CultureInfo.InvariantCulture);
				var toY = double.Parse(numbers[^1], CultureInfo.InvariantCulture);
				if (command.Groups[1].Value == "L" && Math.Abs(toX - x) > 0.5 && Math.Abs(toY - y) > 0.5)
					slanted.Add($"({x}, {y}) to ({toX}, {toY})");
				(x, y) = (toX, toY);
			}
		}

		return slanted;
	}

	[GeneratedRegex(@"<path class=""(?:edge|er-relationship)""[^>]*\sd=""([^""]+)""", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
	private static partial Regex EdgePath();

	[GeneratedRegex(@"([A-Z])([^A-Z]*)", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
	private static partial Regex PathCommand();
}
