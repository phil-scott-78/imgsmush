using BenchmarkDotNet.Running;
using ImgSmush.Benchmarks;

// Dev-only benchmark entry point. With no arguments, run every benchmark in the
// assembly (so a bare `dotnet run -c Release` works); otherwise honour the
// supplied BenchmarkDotNet args, e.g. `--filter *Managed*` or `--list tree`.
string[] effectiveArgs = args.Length == 0 ? ["--filter", "*"] : args;
BenchmarkSwitcher.FromAssembly(typeof(QuantizeBenchmarks).Assembly).Run(effectiveArgs);
