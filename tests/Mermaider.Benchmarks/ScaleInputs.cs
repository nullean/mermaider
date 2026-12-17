using System.Text;

namespace Mermaider.Benchmarks;

/// <summary>Deterministic, in-memory diagrams of any size, so scaling can be measured without fixtures on disk.</summary>
public static class ScaleInputs
{
	/// <summary>One source fanning out to <paramref name="targets"/> targets.</summary>
	public static string FanOut(int targets, string direction = "LR")
	{
		var sb = new StringBuilder().Append("graph ").Append(direction).Append('\n');
		for (var i = 1; i <= targets; i++)
			sb.Append("  API --> Service").Append(i).Append('\n');
		return sb.ToString();
	}

	/// <summary>A straight chain of <paramref name="nodes"/> nodes.</summary>
	public static string Chain(int nodes, string direction = "TD")
	{
		var sb = new StringBuilder().Append("graph ").Append(direction).Append('\n');
		for (var i = 1; i < nodes; i++)
			sb.Append("  N").Append(i).Append(" --> N").Append(i + 1).Append('\n');
		return sb.ToString();
	}

	/// <summary>
	/// Layered DAG: <paramref name="layers"/> layers of <paramref name="width"/> nodes; each node links to two random nodes in the next layer
	/// and, now and then, one two layers down (long edges). Labelled edges on every fifth link.
	/// </summary>
	public static string Layered(int layers, int width, string direction = "TD", int seed = 17)
	{
		var rnd = new Random(seed);
		var sb = new StringBuilder().Append("graph ").Append(direction).Append('\n');
		for (var l = 0; l < layers - 1; l++)
		{
			for (var w = 0; w < width; w++)
			{
				for (var k = 0; k < 2; k++)
				{
					var label = (l + w + k) % 5 == 0 ? "|go|" : "";
					sb
						.Append("  L")
						.Append(l)
						.Append('_')
						.Append(w)
						.Append(" -->")
						.Append(label)
						.Append(" L")
						.Append(l + 1)
						.Append('_')
						.Append(rnd.Next(width))
						.Append('\n');
				}

				if (l + 2 < layers && rnd.Next(6) == 0)
					sb.Append("  L").Append(l).Append('_').Append(w).Append(" --> L").Append(l + 2).Append('_').Append(rnd.Next(width)).Append('\n');
			}
		}

		return sb.ToString();
	}

	/// <summary>Flowchart with <paramref name="groups"/> subgraphs of <paramref name="perGroup"/> nodes, wired in a ring plus cross links.</summary>
	public static string Subgraphs(int groups, int perGroup, int seed = 5)
	{
		var rnd = new Random(seed);
		var sb = new StringBuilder("graph TD\n");
		for (var g = 0; g < groups; g++)
		{
			sb.Append("  subgraph G").Append(g).Append("[Group ").Append(g).Append("]\n");
			for (var i = 0; i < perGroup - 1; i++)
				sb.Append("    G").Append(g).Append('_').Append(i).Append(" --> G").Append(g).Append('_').Append(i + 1).Append('\n');
			sb.Append("  end\n");
		}

		for (var g = 0; g < groups; g++)
		{
			sb.Append("  G").Append(g).Append('_').Append(perGroup - 1).Append(" --> G").Append((g + 1) % groups).Append("_0\n");
			sb.Append("  G").Append(g).Append("_0 --> G").Append(rnd.Next(groups)).Append('_').Append(rnd.Next(perGroup)).Append('\n');
		}

		return sb.ToString();
	}

	public static string Sequence(int messages, int participants = 8)
	{
		var sb = new StringBuilder("sequenceDiagram\n");
		for (var p = 0; p < participants; p++)
			sb.Append("  participant P").Append(p).Append('\n');
		for (var m = 0; m < messages; m++)
		{
			var a = m % participants;
			var b = ((m * 3) + 1) % participants;
			if (a == b)
				b = (b + 1) % participants;
			sb.Append("  P").Append(a).Append(m % 4 == 0 ? "-->>" : "->>").Append('P').Append(b).Append(": message ").Append(m).Append('\n');
		}

		return sb.ToString();
	}

	public static string State(int states)
	{
		var sb = new StringBuilder("stateDiagram-v2\n  [*] --> S0\n");
		for (var i = 0; i < states - 1; i++)
		{
			sb.Append("  S").Append(i).Append(" --> S").Append(i + 1).Append(" : step\n");
			if (i % 4 == 0 && i + 3 < states)
				sb.Append("  S").Append(i).Append(" --> S").Append(i + 3).Append('\n');
		}

		sb.Append("  S").Append(states - 1).Append(" --> [*]\n");
		return sb.ToString();
	}

	public static string Class(int classes)
	{
		var sb = new StringBuilder("classDiagram\n");
		for (var i = 0; i < classes; i++)
		{
			sb.Append("  class C").Append(i).Append(" {\n    +String name\n    +int count\n    +run() void\n    +stop() bool\n  }\n");
			if (i > 0)
				sb.Append("  C").Append((i - 1) / 2).Append(" <|-- C").Append(i).Append('\n');
		}

		return sb.ToString();
	}

	public static string Er(int entities)
	{
		var sb = new StringBuilder("erDiagram\n");
		for (var i = 0; i < entities; i++)
		{
			sb.Append("  E").Append(i).Append(" {\n    int id PK\n    string name\n    int ref FK\n  }\n");
			if (i > 0)
				sb.Append("  E").Append((i - 1) / 2).Append(" ||--o{ E").Append(i).Append(" : has\n");
		}

		return sb.ToString();
	}
}
