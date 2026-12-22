using System.Globalization;
using System.Text;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Engines;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Reports;
using BenchmarkDotNet.Running;
using EasyImageSharp.Benchmarks;

namespace ImageLibraryComparison;

/// <summary>
/// <c>--accuracy</c> prints the accuracy table. <c>--speed</c> times every operation with each library's default
/// threading, and <c>--speed --one-core</c> does the same pinned to one core. Remaining arguments go to BenchmarkDotNet.
/// </summary>
internal static class Program
{
    public static int Main(string[] args)
    {
        Corpus.EnsurePresent();
        if (args.Contains("--accuracy"))
        {
            Console.WriteLine(Accuracy.Report());
            return 0;
        }

        bool oneCore = args.Contains("--one-core");

        // The operations take 5 to 1000 ms, so each iteration is one call. The runtime re-compiles a method with full
        // optimisation after some 30 calls, so a shorter warm-up would time code no long-running process runs.
        Job job = Job.Default.WithStrategy(RunStrategy.Monitoring)
            .WithLaunchCount(1).WithWarmupCount(40).WithIterationCount(15).WithInvocationCount(1).WithUnrollFactor(1);
        if (oneCore)
        {
            job = job.WithAffinity(1).WithEnvironmentVariable("DOTNET_PROCESSOR_COUNT", "1").WithEnvironmentVariable("MAGICK_THREAD_LIMIT", "1");
        }

        ManualConfig config = ManualConfig.Create(DefaultConfig.Instance)
            .AddJob(job)
            .WithArtifactsPath(Corpus.RepoRelative("benchmarks/BenchmarkDotNet.Artifacts"));
        string[] rest = [.. args.Where(a => a is not "--speed" and not "--one-core")];
        Summary[] summaries = [.. BenchmarkSwitcher.FromTypes([typeof(ComparisonBenchmarks)]).Run(rest.Length == 0 ? ["--filter", "*"] : rest, config)];
        foreach (Summary summary in summaries)
        {
            Console.WriteLine(Table(summary));
        }

        return summaries.Length > 0 && summaries.All(s => !s.HasCriticalValidationErrors && s.Reports.All(r => r.Success)) ? 0 : 1;
    }

    private static string Table(Summary summary)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Median milliseconds, lower is better.");
        sb.AppendLine();
        sb.AppendLine("| Operation | " + string.Join(" | ", Engine.Names.Select(n => $"{n} {Engine.Create(n).Version}")) + " |");
        sb.AppendLine("|---|" + string.Concat(Enumerable.Repeat("---:|", Engine.Names.Length)));
        foreach (IGrouping<string, BenchmarkReport> operation in summary.Reports.GroupBy(r => r.BenchmarkCase.Descriptor.WorkloadMethod.Name))
        {
            sb.Append("| " + operation.Key + " |");
            foreach (string name in Engine.Names)
            {
                double? median = operation.FirstOrDefault(r => (string)r.BenchmarkCase.Parameters["Library"] == name)?.ResultStatistics?.Median;
                sb.Append(median is null ? " - |" : string.Create(CultureInfo.InvariantCulture, $" {median / 1e6:F1} |"));
            }

            sb.AppendLine();
        }

        return sb.ToString();
    }
}
