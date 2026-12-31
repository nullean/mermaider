using System.Globalization;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Mermaider.Models;

namespace Mermaider.Tests.Rendering;

/// <summary>
/// Regression for #192: the box behind a label must be wider than its text. The expected widths were measured in a browser.
/// </summary>
public partial class EdgeLabelWidthTests
{
	private const string Text = "Add the user and its domain events";

	[Test]
	[Arguments("Inter", 201.6)]
	[Arguments("Courier New", 244.8)]
	[Arguments("Verdana", 215.0)]
	[Arguments("Montserrat", 216.6)]
	[Arguments("Poppins", 215.1)]
	[Arguments("Work Sans", 210.5)]
	public void The_box_is_wider_than_its_text(string font, double textWidth)
	{
		var svg = MermaidRenderer.RenderSvg($"sequenceDiagram\n  A->>B: {Text}", new RenderOptions { Font = font });

		BoxWidth(svg, Text).Should().BeGreaterThan(textWidth);
	}

	// Tonal sets its labels in weight 600.
	[Test]
	public void The_box_is_wider_than_semibold_text()
	{
		var svg = MermaidRenderer.RenderSvg($"sequenceDiagram\n  A->>B: {Text}", new RenderOptions { Font = "Verdana", Style = DiagramStyle.Tonal });

		BoxWidth(svg, Text).Should().BeGreaterThan(238.8);
	}

	// A monospace font has no Japanese glyphs: the browser takes them from another font, one em (12px) wide each.
	[Test]
	public void The_box_is_wider_than_full_width_characters_in_a_monospace_font()
	{
		const string japanese = "注文を確認する";

		var svg = MermaidRenderer.RenderSvg($"sequenceDiagram\n  A->>B: {japanese}", new RenderOptions { Font = "Courier New" });

		BoxWidth(svg, japanese).Should().BeGreaterThan(japanese.Length * 12);
	}

	[Test]
	public void The_box_of_a_C4_self_relation_grows_away_from_its_loop()
	{
		const string source = $"C4Context\n  System(a, \"A\")\n  Rel(a, a, \"{Text}\")";

		var narrow = MermaidRenderer.RenderSvg(source, new RenderOptions { Font = "Inter" });
		var wide = MermaidRenderer.RenderSvg(source, new RenderOptions { Font = "Courier New" });

		Number(LabelBox(wide, Text).Groups["x"]).Should().BeApproximately(Number(LabelBox(narrow, Text).Groups["x"]), 0.01);
	}

	[Test]
	[Arguments("Inter", DiagramStyle.Quiet)]
	[Arguments("Courier New", DiagramStyle.Quiet)]
	[Arguments("Verdana", DiagramStyle.Tonal)]
	[Arguments("Inter", DiagramStyle.Blueprint)] // draws its labels in a monospace font
	public void The_box_of_a_C4_relation_lies_between_its_elements(string font, DiagramStyle style)
	{
		var svg = MermaidRenderer.RenderSvg(
			$"C4Context\n  System(a, \"A\")\n  System(b, \"B\")\n  Rel(a, b, \"{Text}\")",
			new RenderOptions { Font = font, Style = style }
		);

		var box = LabelBox(svg, Text);
		var line = C4Line().Match(svg);
		var left = Number(box.Groups["x"]);
		left.Should().BeGreaterThan(Number(line.Groups["start"]));
		(left + Number(box.Groups["width"])).Should().BeLessThan(Number(line.Groups["end"]));
	}

	// A self message puts its label to the right of its loop, which ends 30px from the lifeline.
	[Test]
	[Arguments("Inter", Text)]
	[Arguments("Courier New", Text)]
	[Arguments("Poppins", "WWW MAMMOTH WWW MAMMOTH")]
	public void The_box_of_a_self_message_lies_between_its_loop_and_the_edge_of_the_drawing(string font, string text)
	{
		var svg = MermaidRenderer.RenderSvg($"sequenceDiagram\n  A->>A: {text}", new RenderOptions { Font = font });

		var box = LabelBox(svg, text);
		var left = Number(box.Groups["x"]);
		left.Should().BeGreaterThan(Number(Lifeline().Match(svg).Groups[1]) + 30);
		(left + Number(box.Groups["width"])).Should().BeLessThan(Width(svg));
	}

	[Test]
	[Arguments("Inter")]
	[Arguments("Verdana")]
	[Arguments("Courier New")]
	public void A_preset_never_changes_the_width_of_the_drawing(string font)
	{
		const string self = $"sequenceDiagram\n  A->>A: {Text}";
		const string relation = $"C4Context\n  System(a, \"A\")\n  System(b, \"B\")\n  Rel(a, b, \"{Text}\")";
		foreach (var source in new[] { self, relation })
		{
			var widths = Enum.GetValues<DiagramStyle>().Select(
				style => Width(MermaidRenderer.RenderSvg(source, new RenderOptions { Font = font, Style = style }))
			);

			widths.Distinct().Should().ContainSingle();
		}
	}

	private static double BoxWidth(string svg, string text) => Number(LabelBox(svg, text).Groups["width"]);

	private static Match LabelBox(string svg, string text) => LabelBoxes().Matches(svg).Single(m => m.Groups["text"].Value == text);

	private static double Width(string svg) => Number(DrawingWidth().Match(svg).Groups[1]);

	private static double Number(Group group) => double.Parse(group.Value, CultureInfo.InvariantCulture);

	[GeneratedRegex(@"<line[^>]*\sx1=""([^""]+)""", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
	private static partial Regex Lifeline();

	[GeneratedRegex(@"<path class=""c4-relation""[^>]*\sd=""M(?<start>[^,]+),[^ ]+ L(?<end>[^,]+),", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
	private static partial Regex C4Line();

	[GeneratedRegex(@"<svg[^>]*\sviewBox=""0 0 ([^ ]+) ", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
	private static partial Regex DrawingWidth();

	[GeneratedRegex(@"<rect x=""(?<x>[^""]+)""[^>]*\swidth=""(?<width>[^""]+)""[^>]*/>\s*<text [^>]*>(?<text>[^<]*)", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
	private static partial Regex LabelBoxes();
}
