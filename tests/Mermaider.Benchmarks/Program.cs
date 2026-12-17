using BenchmarkDotNet.Running;
using Mermaider.Benchmarks;

if (args.Length > 0 && args[0] == "probe")
{
	ScaleProbe.Run(args.Length > 1 ? args[1] : null);
	return;
}

if (args.Length > 1 && args[0] == "er-phases")
{
	ScaleProbe.ErPhases(int.Parse(args[1]));
	return;
}

BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
