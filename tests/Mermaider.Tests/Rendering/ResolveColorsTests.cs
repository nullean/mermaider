using AwesomeAssertions;
using Mermaider.Models;
using Mermaider.Theming;

namespace Mermaider.Tests.Rendering;

public class ResolveColorsTests
{
	[Test]
	public void Resolves_var_and_mix_to_hex()
	{
		var svg = """<svg style="--bg:#FFFFFF;--fg:#000000"><rect fill="color-mix(in srgb, var(--fg) 50%, var(--bg))" stroke="var(--fg)"/></svg>""";

		var resolved = SvgColorResolver.Resolve(svg);

		resolved.Should().Contain("fill=\"#808080\"").And.Contain("stroke=\"#000000\"");
	}

	[Test]
	public void Var_fallback_is_used_when_the_property_is_unset()
	{
		SvgColorResolver.Resolve("""<svg style="--bg:#FFFFFF"><rect fill="var(--accent, var(--bg))"/></svg>""").Should().Contain("fill=\"#FFFFFF\"");
	}

	[Test]
	public void Mix_with_transparent_keeps_the_colour_and_scales_alpha()
	{
		SvgColorResolver
			.Resolve("""<svg style="--fg:#102030"><rect fill="color-mix(in srgb, var(--fg) 12%, transparent)"/></svg>""")
			.Should()
			.Contain("fill=\"rgba(16,32,48,0.12)\"");
	}

	[Test]
	public void Unknown_expressions_are_left_untouched()
	{
		var svg = """<svg><rect fill="var(--missing)"/></svg>""";
		SvgColorResolver.Resolve(svg).Should().Be(svg);
	}

	[Test]
	public void Resolving_twice_changes_nothing()
	{
		var once = MermaidRenderer.RenderSvg("flowchart TD\n A-->B", new RenderOptions { ResolveColors = true });
		SvgColorResolver.Resolve(once).Should().Be(once);
	}

	[Test]
	public void Default_output_still_uses_css_expressions()
	{
		MermaidRenderer.RenderSvg("flowchart TD\n A-->B").Should().Contain("color-mix(");
	}

	[Test]
	[Arguments(DiagramStyle.Quiet, 1)]
	[Arguments(DiagramStyle.Blueprint, 2)]
	[Arguments(DiagramStyle.Tonal, 2)]
	public void Every_diagram_type_has_no_css_expressions_left(DiagramStyle style, int elevation)
	{
		string[] sources =
		[
			"flowchart TD\n A[Open]-->B{Md?}\n B-- yes -->C[Parse]\n subgraph g\n C\n end",
			"stateDiagram-v2\n [*]-->A\n A-->[*]",
			"sequenceDiagram\n A->>B: hi\n Note over A,B: n",
			"classDiagram\n A <|-- B",
			"erDiagram\n A ||--o{ B : has",
			"pie\n \"a\": 1\n \"b\": 2",
			"gantt\n dateFormat YYYY-MM-DD\n section S\n T :2024-01-01, 3d",
			"journey\n title t\n section s\n x: 5: Me",
			"mindmap\n root\n  a\n  b",
			"timeline\n 2020 : a",
			"xychart-beta\n x-axis [a,b]\n bar [1,2]",
			"quadrantChart\n x-axis L --> R\n y-axis L --> H\n P: [0.3, 0.6]",
		];
		foreach (var dark in new[] { false, true })
		{
			foreach (var source in sources)
			{
				var options = new RenderOptions
				{
					ResolveColors = true,
					Style = style,
					Elevation = elevation,
					Bg = dark ? "#18181B" : null,
					Fg = dark ? "#FAFAFA" : null,
				};
				var svg = MermaidRenderer.RenderSvg(source, options);
				svg.Should().NotContain("color-mix(", source).And.NotContain("var(", source);
			}
		}
	}
}
