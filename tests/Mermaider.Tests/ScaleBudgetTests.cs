using System.Text;
using AwesomeAssertions;
using Mermaider.Models;

namespace Mermaider.Tests;

/// <summary>
/// Allocation budgets for large generated diagrams. Bytes allocated by the calling thread are deterministic, unlike time, so
/// a regression that allocates per crossing check or per candidate (the kind that turned a 40-target fan-out into 250 MiB)
/// fails here on any runner. Each ceiling sits about three times above the measured figure.
/// </summary>
public class ScaleBudgetTests
{
	private const long MiB = 1024 * 1024;

	[Test]
	public void Er_80_entities_stay_within_allocation_budget()
	{
		var sb = new StringBuilder("erDiagram\n");
		for (var i = 0; i < 80; i++)
		{
			sb.Append("  E").Append(i).Append(" {\n    int id PK\n    string name\n    int ref FK\n  }\n");
			if (i > 0)
				sb.Append("  E").Append((i - 1) / 2).Append(" ||--o{ E").Append(i).Append(" : has\n");
		}

		// measured 25 MiB; the per-call edge lists in crossing minimisation used to take 214 MiB
		AllocatedByOneRender(sb.ToString()).Should().BeLessThan(80 * MiB);
	}

	[Test]
	public void Class_80_classes_stay_within_allocation_budget()
	{
		var sb = new StringBuilder("classDiagram\n");
		for (var i = 0; i < 80; i++)
		{
			sb.Append("  class C").Append(i).Append(" {\n    +String name\n    +run() void\n  }\n");
			if (i > 0)
				sb.Append("  C").Append((i - 1) / 2).Append(" <|-- C").Append(i).Append('\n');
		}

		// measured 7 MiB, 27 MiB before the crossing counts reused their buffers
		AllocatedByOneRender(sb.ToString()).Should().BeLessThan(20 * MiB);
	}

	private static long AllocatedByOneRender(string source)
	{
		// no render deadline: a slow, busy runner must not turn an allocation check into a timeout
		var options = new RenderOptions { Limits = ResourceLimits.Unlimited };
		_ = MermaidRenderer.RenderSvg(source, options); // warm: JIT, static tables, pools
		var before = GC.GetAllocatedBytesForCurrentThread();
		var svg = MermaidRenderer.RenderSvg(source, options);
		var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
		svg.Should().StartWith("<svg");
		return allocated;
	}
}
