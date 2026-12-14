using System.Collections.Concurrent;
using Esiur.Core;
using Esiur.Misc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Esiur.AspNetCore;

/// <summary>
/// Forwards <see cref="Global.SystemLog"/> to the host's <see cref="ILogger"/>s while the host
/// runs: the source of each entry becomes the category <c>Esiur.{source}</c> (a <c>:</c> in the
/// source becomes a <c>.</c>), and <see cref="LogType.Debug"/>, <see cref="LogType.Warning"/> and
/// <see cref="LogType.Error"/> become the levels of the same names.
/// </summary>
/// <remarks>
/// <see cref="Global.SystemLog"/> is process-wide, so every host in a process that forwards it
/// receives the entries of every Warehouse in the process. It starts before the Esiur runtime and
/// stops after it, so that start-up and shut-down errors are forwarded too.
/// </remarks>
internal sealed class EsiurLogBridge : IHostedService, IDisposable
{
    internal const string CategoryPrefix = "Esiur.";

    private readonly ILoggerFactory loggerFactory;
    private readonly bool enabled;
    private readonly ConcurrentDictionary<string, ILogger> loggers = new(StringComparer.Ordinal);
    private int subscribed;

    public EsiurLogBridge(ILoggerFactory loggerFactory, IOptions<EsiurOptions> options)
    {
        this.loggerFactory = loggerFactory;
        enabled = options.Value.ForwardSystemLog;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (enabled && Interlocked.Exchange(ref subscribed, 1) == 0)
            Global.SystemLog += Forward;

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Unsubscribe();
        return Task.CompletedTask;
    }

    public void Dispose() => Unsubscribe();

    private void Unsubscribe()
    {
        if (Interlocked.Exchange(ref subscribed, 0) == 1)
            Global.SystemLog -= Forward;
    }

    internal static string CategoryOf(string? source)
        => CategoryPrefix + (string.IsNullOrWhiteSpace(source)
            ? "Unknown"
            : source.Trim().Replace(':', '.'));

    internal static LogLevel LevelOf(LogType type) => type switch
    {
        LogType.Debug => LogLevel.Debug,
        LogType.Warning => LogLevel.Warning,
        LogType.Error => LogLevel.Error,
        _ => LogLevel.Information,
    };

    private void Forward(string service, LogType type, string message)
    {
        try
        {
            var logger = loggers.GetOrAdd(
                service ?? string.Empty,
                static (source, factory) => factory.CreateLogger(CategoryOf(source)),
                loggerFactory);
            var level = LevelOf(type);

            if (logger.IsEnabled(level))
                logger.Log(level, "{EsiurMessage}", message);
        }
        catch
        {
            // Logging must never fail the code that logged.
        }
    }
}
