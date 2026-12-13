using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mermaider.Examples;
using Mermaider.Layout;
using Mermaider.Models;
using Mermaider.Parsing;

namespace Mermaider.Tests.Snapshots.LayoutSkeleton;

/// <summary>
/// Measures flowchart layout against mermaid.js over the gallery flowcharts plus the compound-diagram corpus in
/// <c>Corpus/*.mmd</c>, and writes a static comparison site so a layout change can be judged by eye and by number.
/// <para>
/// Run it once per state of the code, with a label for each:
/// </para>
/// <code>
/// SCOREBOARD_OUT=/tmp/board SCOREBOARD_LABEL=before dotnet run --project tests/Mermaider.Tests -- --treenode-filter "*LayoutScoreboard*"
/// # change the layout
/// SCOREBOARD_OUT=/tmp/board SCOREBOARD_LABEL=after dotnet run --project tests/Mermaider.Tests -- --treenode-filter "*LayoutScoreboard*"
/// open /tmp/board/index.html
/// </code>
/// <para>
/// The site compares any two labels row by row: agreement with mermaid.js (layers, order within a layer, order of sibling
/// subgraphs), the visual lint count, and the number of corner turns in all routes. mermaid.js references for the corpus
/// are rendered with the repo's <c>mmdc</c> install and cached in the gitignored <c>Snapshots/Reference/mermaidjs</c>; delete the cache
/// after updating mermaid-cli. The committed <c>.mjs.ir.txt</c> files are not used here, because a newer mermaid.js can place the same diagram differently.
/// Without <c>SCOREBOARD_OUT</c> the test does nothing.
/// </para>
/// </summary>
public partial class LayoutScoreboard
{
	private static string Here([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

	private static readonly string MjsDir = Path.Combine(Here(), "..", "Reference", "mermaidjs");
	private static readonly string CorpusDir = Path.Combine(Here(), "Corpus");
	private static readonly string SiteTemplate = Path.Combine(Here(), "Scoreboard", "index.html");

	[GeneratedRegex(@"^\s*(flowchart|graph)\b", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
	private static partial Regex FlowchartHeader();

	private sealed record Case(string Slug, string Kind, string Source);

	private sealed record Row(
		string Slug,
		string Kind,
		double? Layer,
		double? Order,
		double? Subgraphs,
		int Lint,
		int Turns,
		int TurnsMjs,
		int Edges,
		string? Error,
		int Ports = 0,
		int PortMiss = 0,
		int Overlaps = 0,
		int ShortEnds = 0,
		int EarlyCross = 0,
		int Crossings = 0,
		int? DrawnTurns = null,
		int? DrawnCrossings = null,
		int? DrawnOverlaps = null,
		int? MjsDrawnTurns = null,
		int? MjsCrossings = null,
		int? MjsOverlaps = null
	);

	private static IEnumerable<Case> Corpus()
	{
		foreach (var ex in DiagramExamples.All.Where(e => e.Category == DiagramCategory.Flowchart).OrderBy(e => e.Slug, StringComparer.Ordinal))
			yield return new Case(ex.Slug, "gallery", ex.Source);

		foreach (var ex in DiagramExamples
			.All
			.Where(e => e.Category == DiagramCategory.RealWorld && FlowchartHeader().IsMatch(e.Source))
			.OrderBy(e => e.Slug, StringComparer.Ordinal))
			yield return new Case(ex.Slug, "realworld", ex.Source);

		foreach (var ex in DiagramExamples.All.Where(e => e.Category == DiagramCategory.State).OrderBy(e => e.Slug, StringComparer.Ordinal))
			yield return new Case(ex.Slug, "state", ex.Source);

		foreach (var ex in DiagramExamples.All.Where(e => e.Category == DiagramCategory.Class).OrderBy(e => e.Slug, StringComparer.Ordinal))
			yield return new Case(ex.Slug, "class", ex.Source);

		foreach (var ex in DiagramExamples.All.Where(e => e.Category == DiagramCategory.Er).OrderBy(e => e.Slug, StringComparer.Ordinal))
			yield return new Case(ex.Slug, "er", ex.Source);

		foreach (var file in Directory.EnumerateFiles(CorpusDir, "*.mmd").Order(StringComparer.Ordinal))
			yield return new Case(Path.GetFileNameWithoutExtension(file), "corpus", File.ReadAllText(file));
	}

	// What one diagram contributes to the board: its drawing as a graph (so every kind is linted and counted the same way),
	// and the layer/order skeletons wherever the kind has them.
	private sealed record Laid(PositionedGraph Positioned, Direction Direction, LayoutSkeleton? Mine, Func<string, LayoutSkeleton?> MjsOf);

	private static Laid Layout(Case c)
	{
		var (cleaned, _) = DiagramPreprocessor.Process(c.Source);
		var lines = MermaidRenderer.PreprocessLines(cleaned);
		switch (c.Kind)
		{
			case "class":
				{
					var diagram = ClassParser.Parse(lines);
					var laid = LightweightClassLayoutEngine.Layout(diagram);
					var nodes = laid.Classes.Select(n => Node(n.Id, n.Label, n.X, n.Y, n.Width, n.Height)).ToList();
					var edges = laid.Relationships.Select(r => Edge(r.From, r.To, r.Label, r.Points, r.LabelPosition)).ToList();
					return new Laid(Graph(laid.Width, laid.Height, nodes, edges), diagram.Direction ?? Direction.TD, null, _ => null);
				}
			case "er":
				{
					var diagram = ErParser.Parse(lines);
					var laid = LightweightErLayoutEngine.Layout(diagram);
					var nodes = laid.Entities.Select(n => Node(n.Id, n.Label, n.X, n.Y, n.Width, n.Height)).ToList();
					var edges = laid.Relationships.Select(r => Edge(r.Entity1, r.Entity2, r.Label, r.Points, r.LabelPosition)).ToList();
					return new Laid(
						Graph(laid.Width, laid.Height, nodes, edges),
						diagram.Direction ?? Direction.TD,
						MermaiderSkeletonExtractor.Extract(laid),
						svg => MermaidJsSkeletonExtractor.Extract(svg, c.Source)
					);
				}
			default:
				{
					var graph = c.Kind == "state" ? StateParser.Parse(lines) : FlowchartParser.Parse(lines);
					var positioned = LightweightLayoutEngine.Layout(graph);
					return new Laid(
						positioned,
						graph.Direction,
						MermaiderGraphSkeletonExtractor.Extract(graph, positioned),
						// always extracted from a fresh mermaid.js render: the committed IR files come from whichever mermaid.js was installed
						// when they were generated, and a newer dagre can place the same diagram differently
						svg => c.Kind == "state"
							? MermaidJsStateSkeletonExtractor.Extract(svg, c.Source)
							: MermaidJsFlowchartSkeletonExtractor.Extract(svg, c.Source)
					);
				}
		}
	}

	private static PositionedNode Node(string id, string label, double x, double y, double w, double h) =>
		new() { Id = id, Label = label, Shape = NodeShape.Rectangle, X = x, Y = y, Width = w, Height = h, };

	private static PositionedEdge Edge(string from, string to, string? label, IReadOnlyList<Point> points, Point? labelAt) =>
		new()
		{
			Source = from,
			Target = to,
			Label = string.IsNullOrEmpty(label) ? null : label,
			Style = EdgeStyle.Solid,
			HasArrowStart = false,
			HasArrowEnd = true,
			Points = points,
			LabelPosition = labelAt,
		};

	private static PositionedGraph Graph(double width, double height, List<PositionedNode> nodes, List<PositionedEdge> edges) =>
		new() { Width = width, Height = height, Nodes = nodes, Edges = edges, Groups = [], };

	// Number of corner turns over all routes, after dropping repeated and collinear points.
	private static int Turns(PositionedGraph g)
	{
		var turns = 0;
		foreach (var e in g.Edges)
		{
			var pts = new List<(double X, double Y)>();
			foreach (var p in e.Points)
			{
				if (pts.Count == 0 || Math.Abs(pts[^1].X - p.X) > 0.5 || Math.Abs(pts[^1].Y - p.Y) > 0.5)
					pts.Add((p.X, p.Y));
			}

			for (var i = 1; i + 1 < pts.Count; i++)
			{
				var horizontalIn = Math.Abs(pts[i].Y - pts[i - 1].Y) <= 0.5;
				var horizontalOut = Math.Abs(pts[i + 1].Y - pts[i].Y) <= 0.5;
				var verticalIn = Math.Abs(pts[i].X - pts[i - 1].X) <= 0.5;
				var verticalOut = Math.Abs(pts[i + 1].X - pts[i].X) <= 0.5;
				if ((horizontalIn && verticalOut) || (verticalIn && horizontalOut))
					turns++;
				else if (!(horizontalIn && horizontalOut) && !(verticalIn && verticalOut))
					turns++; // a diagonal joint counts as a turn too
			}
		}

		return turns;
	}

	// Fraction of sibling subgraph pairs that stack in the same order as in mermaid.js (the same layer, or one before the other).
	private static double? SubgraphOrder(LayoutSkeleton reference, LayoutSkeleton actual)
	{
		var actualById = actual.Groups.ToDictionary(g => g.Id, StringComparer.Ordinal);
		var agree = 0;
		var total = 0;
		foreach (var siblings in reference.Groups.GroupBy(g => g.ParentId ?? string.Empty, StringComparer.Ordinal))
		{
			var list = siblings.Where(g => actualById.ContainsKey(g.Id)).ToList();
			for (var i = 0; i < list.Count; i++)
			{
				for (var j = i + 1; j < list.Count; j++)
				{
					total++;
					var r = Math.Sign(list[i].Layer - list[j].Layer);
					var a = Math.Sign(actualById[list[i].Id].Layer - actualById[list[j].Id].Layer);
					if (r == a)
						agree++;
				}
			}
		}

		return total == 0 ? null : (double)agree / total;
	}

	private static async Task<string> MjsSvg(Case c)
	{
		Directory.CreateDirectory(MjsDir);
		var path = Path.Combine(MjsDir, $"{c.Slug}.svg");
		if (!File.Exists(path))
			await File.WriteAllTextAsync(path, await MmdcRenderer.RenderAsync(c.Source));
		return await File.ReadAllTextAsync(path);
	}

	[Test]
	public async Task Write_scoreboard()
	{
		var outDir = Environment.GetEnvironmentVariable("SCOREBOARD_OUT");
		if (string.IsNullOrEmpty(outDir))
			return;

		var label = Environment.GetEnvironmentVariable("SCOREBOARD_LABEL") ?? "run";
		var runDir = Path.Combine(outDir, "runs", label);
		Directory.CreateDirectory(runDir);
		Directory.CreateDirectory(Path.Combine(outDir, "mjs"));
		Directory.CreateDirectory(Path.Combine(outDir, "sources"));

		var rows = new List<Row>();
		foreach (var c in Corpus())
		{
			try
			{
				var laid = Layout(c);
				var positioned = laid.Positioned;
				var mjsSvg = await MjsSvg(c);
				var mine = laid.Mine;
				var mjs = laid.MjsOf(mjsSvg);

				await File.WriteAllTextAsync(Path.Combine(runDir, $"{c.Slug}.svg"), MermaidRenderer.RenderSvg(c.Source));
				await File.WriteAllTextAsync(Path.Combine(outDir, "mjs", $"{c.Slug}.svg"), mjsSvg);
				await File.WriteAllTextAsync(Path.Combine(outDir, "sources", $"{c.Slug}.mmd"), c.Source);

				var lint = VisualLint.Run(positioned, laid.Direction);
				await File.WriteAllLinesAsync(Path.Combine(runDir, $"{c.Slug}.lint.txt"), lint.Select(v => v.ToString()));
				await File.WriteAllLinesAsync(
					Path.Combine(runDir, $"{c.Slug}.routes.txt"),
					positioned.Edges.Select(
						e => $"{e.Source}->{e.Target}: " + string.Join(
							" ",
							e.Points.Select(q => string.Create(CultureInfo.InvariantCulture, $"({q.X:0.#},{q.Y:0.#})"))
						)
					)
				);
				var ports = PortMetric.Measure(positioned);
				var routeQuality = RouteMetric.Measure(positioned);
				await File.WriteAllLinesAsync(Path.Combine(runDir, $"{c.Slug}.quality.txt"), RouteMetric.Describe(positioned));
				await File.WriteAllLinesAsync(Path.Combine(runDir, $"{c.Slug}.ports.txt"), PortMetric.Describe(positioned));
				var drawn = DrawnLines.Ours(positioned);
				var theirs = DrawnLines.FromSvg(mjsSvg);
				// only comparable when mermaid.js drew (all but one of) the same number of lines
				var sameLines = Math.Abs(theirs.Lines - drawn.Lines) <= 1;
				var compared = mine is not null && mjs is not null;
				rows.Add(
					new Row(
						c.Slug,
						c.Kind,
						compared ? SkeletonComparer.LayerAgreement(mjs!, mine!) : null,
						compared ? SkeletonComparer.MirrorToleratedOrderAgreement(mjs!, mine!) : null,
						compared ? SubgraphOrder(mjs!, mine!) : null,
						lint.Count,
						Turns(positioned),
						mjs?.Edges.Sum(e => Math.Max(0, e.RouteSig.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length - 1)) ?? 0,
						positioned.Edges.Count,
						null,
						ports.Ports,
						ports.Misses,
						routeQuality.Overlaps,
						routeQuality.ShortEnds,
						routeQuality.EarlyCrossings,
						routeQuality.Crossings,
						drawn.Turns,
						drawn.Crossings,
						drawn.Overlaps,
						sameLines ? theirs.Turns : null,
						sameLines ? theirs.Crossings : null,
						sameLines ? theirs.Overlaps : null
					)
				);
			}
			catch (Exception ex)
			{
				rows.Add(new Row(c.Slug, c.Kind, null, null, null, 0, 0, 0, 0, ex.Message));
			}
		}

		var json = JsonSerializer.Serialize(new { label, created = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture), rows });
		await File.WriteAllTextAsync(Path.Combine(runDir, "scoreboard.json"), json);
		await WriteSite(outDir);
		Console.WriteLine($"Scoreboard '{label}': {rows.Count} diagrams, open {Path.Combine(outDir, "index.html")}");
	}

	// data.js lists every run found under runs/, oldest first, so the page needs no server.
	private static async Task WriteSite(string outDir)
	{
		var runs = Directory
			.EnumerateDirectories(Path.Combine(outDir, "runs"))
			.Select(d => Path.Combine(d, "scoreboard.json"))
			.Where(File.Exists)
			.Select(p => (Json: File.ReadAllText(p), Created: File.GetLastWriteTimeUtc(p)))
			.OrderBy(r => r.Created)
			.Select(r => r.Json);
		await File.WriteAllTextAsync(Path.Combine(outDir, "data.js"), "window.SCOREBOARD = [" + string.Join(",", runs) + "];\n");
		File.Copy(SiteTemplate, Path.Combine(outDir, "index.html"), true);
	}
}
