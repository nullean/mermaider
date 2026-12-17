using System.Diagnostics;

namespace Mermaider.Benchmarks;

/// <summary>
/// Quick scaling table (one warm call, then the median of a few): <c>dotnet run -c Release --project tests/Mermaider.Benchmarks -- probe [filter]</c>.
/// Much faster than BenchmarkDotNet for spotting which shape or size goes super-linear.
/// </summary>
public static class ScaleProbe
{
	/// <summary>Parse / layout / render split for ER, where scaling is worst after flowcharts.</summary>
	public static void ErPhases(int entities)
	{
		var lines = ScaleInputs.Er(entities).Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToArray();
		for (var round = 0; round < 3; round++)
		{
			var (a0, t0) = (GC.GetAllocatedBytesForCurrentThread(), Stopwatch.GetTimestamp());
			var model = Mermaider.Parsing.ErParser.Parse(lines);
			var (a1, t1) = (GC.GetAllocatedBytesForCurrentThread(), Stopwatch.GetTimestamp());
			var laid = Mermaider.Layout.LightweightErLayoutEngine.Layout(model);
			var (a2, t2) = (GC.GetAllocatedBytesForCurrentThread(), Stopwatch.GetTimestamp());
			Console.WriteLine(
				$"ER {entities} round {round}: parse {Stopwatch.GetElapsedTime(t0, t1).TotalMilliseconds:F1} ms {(a1 - a0) / 1048576.0:F1} MiB | layout {Stopwatch.GetElapsedTime(t1, t2).TotalMilliseconds:F1} ms {(a2 - a1) / 1048576.0:F1} MiB ({laid.Entities.Count} entities)"
			);
		}
	}

	public static void Run(string? filter)
	{
		var cases = new List<(string Name, string Source)>();
		foreach (var n in new[] { 20, 40, 80, 160 })
			cases.Add(($"fanout-LR {n}", ScaleInputs.FanOut(n)));
		foreach (var n in new[] { 20, 40, 80, 160 })
			cases.Add(($"fanout-TD {n}", ScaleInputs.FanOut(n, "TD")));
		foreach (var n in new[] { 100, 400, 1600 })
			cases.Add(($"chain {n}", ScaleInputs.Chain(n)));
		foreach (var (l, w) in new[] { (6, 6), (10, 10), (14, 14), (20, 20) })
			cases.Add(($"layered-TD {l}x{w} ({l * w} nodes)", ScaleInputs.Layered(l, w)));
		foreach (var (l, w) in new[] { (6, 6), (10, 10), (14, 14) })
			cases.Add(($"layered-LR {l}x{w} ({l * w} nodes)", ScaleInputs.Layered(l, w, "LR")));
		foreach (var (g, p) in new[] { (4, 5), (8, 8), (16, 10) })
			cases.Add(($"subgraphs {g}x{p}", ScaleInputs.Subgraphs(g, p)));
		foreach (var n in new[] { 100, 400, 1600 })
			cases.Add(($"sequence {n} msgs", ScaleInputs.Sequence(n)));
		foreach (var n in new[] { 50, 200, 800 })
			cases.Add(($"state {n}", ScaleInputs.State(n)));
		foreach (var n in new[] { 20, 80, 320 })
			cases.Add(($"class {n}", ScaleInputs.Class(n)));
		foreach (var n in new[] { 20, 80, 320 })
			cases.Add(($"er {n}", ScaleInputs.Er(n)));

		Console.WriteLine($"{"case",-34} {"ms",10} {"MiB alloc",11} {"svg KiB",9} hash");
		foreach (var (name, source) in cases)
		{
			if (filter is not null && !name.Contains(filter, StringComparison.OrdinalIgnoreCase))
				continue;
			try
			{
				var svg = MermaidRenderer.RenderSvg(source); // warm
				var times = new List<double>();
				var allocs = new List<long>();
				var budget = Stopwatch.StartNew();
				for (var i = 0; i < 5 && budget.Elapsed < TimeSpan.FromSeconds(20); i++)
				{
					var a0 = GC.GetAllocatedBytesForCurrentThread();
					var t0 = Stopwatch.GetTimestamp();
					svg = MermaidRenderer.RenderSvg(source);
					times.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
					allocs.Add(GC.GetAllocatedBytesForCurrentThread() - a0);
				}

				times.Sort();
				allocs.Sort();
				Console.WriteLine(
					$"{name,-34} {times[times.Count / 2],10:F1} {allocs[allocs.Count / 2] / 1048576.0,11:F2} {svg.Length / 1024.0,9:F0} {Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(svg)))[..10]}"
				);
			}
			catch (Exception e)
			{
				Console.WriteLine($"{name,-34} {e.GetType().Name}: {e.Message.Split('\n')[0]}");
			}
		}
	}
}
