// Generated from DholeSystem/scaffolds/worker-health/DholeWorkerReadiness.cs (contract v1).
// A fresh snapshot requires real processing evidence; a running host alone is never Ready.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Dhole.WorkerHealth;

internal static class WorkerReadiness
{
    public const string SnapshotPath = "/tmp/dhole-worker-health.json";
    private sealed record Probe(int MaximumAgeSeconds, long LastCycle, bool Successful);
    private static readonly ConcurrentDictionary<string, Probe> Probes = new(StringComparer.Ordinal);
    private static long started = Stopwatch.GetTimestamp();
    private static string service = "";

    public static void Install(IServiceCollection services, string serviceKey)
    {
        service = serviceKey;
        started = Stopwatch.GetTimestamp();
        Probes.Clear();
        services.AddHostedService<Publisher>();
    }

    public static void Require(string name, int maximumAgeSeconds = 120)
    {
        if (maximumAgeSeconds is < 30 or > 3600)
            throw new ArgumentOutOfRangeException(nameof(maximumAgeSeconds));
        Probes.TryAdd(name, new Probe(maximumAgeSeconds, 0, false));
    }

    // Only instrumented business-loop outcomes can update a required probe.
    public static void Record(string name, bool successful)
    {
        if (Probes.TryGetValue(name, out var probe))
            Probes[name] = probe with { LastCycle = Stopwatch.GetTimestamp(), Successful = successful };
    }

    public static async Task<T> ObserveAsync<T>(string name, Func<Task<T>> action, Func<T, bool> successful, CancellationToken ct)
    {
        try
        {
            var result = await action();
            Record(name, successful(result));
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { Record(name, false); throw; }
    }

    // The 0.2.0 framework registers its actual processors as scoped implementation types.
    // Retain scope disposal and do not alter an unexpected registration. Its probe remains unverified.
    public static void DecorateScoped<T>(IServiceCollection services, Func<T, T> wrap) where T : class
    {
        var matches = services.Where(d => d.ServiceType == typeof(T) && !d.IsKeyedService).ToArray();
        if (matches.Length != 1 || matches[0].Lifetime != ServiceLifetime.Scoped ||
            matches[0].ImplementationType is not { } implementation)
            return;
        services.Remove(matches[0]);
        if (!services.Any(d => d.ServiceType == implementation && !d.IsKeyedService))
            services.AddScoped(implementation);
        services.AddScoped<T>(sp => wrap((T)sp.GetRequiredService(implementation)));
    }

    internal static Dictionary<string, string> Evaluate()
    {
        var states = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, probe) in Probes.OrderBy(x => x.Key))
        {
            states[name] = probe.LastCycle == 0
                ? (Stopwatch.GetElapsedTime(started).TotalSeconds <= probe.MaximumAgeSeconds ? "starting" : "stale")
                : !probe.Successful ? "failed"
                : Stopwatch.GetElapsedTime(probe.LastCycle).TotalSeconds > probe.MaximumAgeSeconds ? "stale"
                : "ready";
        }
        return states;
    }

    // Use the existing registered dependency/backlog checks, not a synthetic successful job.
    // A native check's Degraded result also blocks readiness.
    private sealed class Publisher(IServiceProvider services, ILogger<Publisher> logger) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            var native = "not_configured";
            var nextNative = 0L;
            try { File.Delete(SnapshotPath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    if (nextNative == 0 || Stopwatch.GetElapsedTime(nextNative).TotalSeconds >= 60)
                    {
                        nextNative = Stopwatch.GetTimestamp();
                        using var scope = services.CreateScope();
                        var checker = scope.ServiceProvider.GetService<HealthCheckService>();
                        if (checker is not null)
                        {
                            using var limit = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                            limit.CancelAfter(TimeSpan.FromSeconds(8));
                            try
                            {
                                var report = await checker.CheckHealthAsync(limit.Token);
                                native = report.Entries.Count == 0 ? "not_configured"
                                    : report.Status == HealthStatus.Healthy ? "ready" : "failed";
                            }
                            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                            catch (Exception) { native = "failed"; }
                        }
                    }
                    var checks = Evaluate();
                    var status = checks.Count == 0 ? "disabled"
                        : native == "failed" || checks.Values.Any(x => x is "failed" or "stale") ? "unhealthy"
                        : checks.Values.Any(x => x == "starting") ? "starting" : "ready";
                    var version = Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3);
                    var json = JsonSerializer.Serialize(new
                    {
                        schemaVersion = 1, service, version, status, checkedAt = DateTimeOffset.UtcNow,
                        checks, nativeHealth = native
                    });
                    var temporary = SnapshotPath + ".new";
                    await File.WriteAllTextAsync(temporary, json, stoppingToken);
                    File.Move(temporary, SnapshotPath, overwrite: true);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception error)
                {
                    // Do not log connection strings or business payloads.
                    logger.LogWarning("Worker health snapshot unavailable ({ErrorType})", error.GetType().Name);
                }
                await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
            }
        }
    }
}
