using System.Collections.Concurrent;
using System.Net;
using Esiur.AspNetCore;
using Esiur.Core;
using Esiur.Misc;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Esiur.Tests.Unit;

/// <summary>Esiur's own log reaches the host's ILogger under <c>Esiur.{source}</c>.</summary>
public sealed class AspNetCoreLoggingTests
{
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task SystemLog_IsForwardedWithCategoryAndLevel_WhileTheHostRuns()
    {
        var capture = new CapturingLoggerProvider();
        var source = "LogBridgeTest:" + Guid.NewGuid().ToString("N");
        await using var application = Build(capture, forward: true);

        Global.Log(source, LogType.Error, "before start");
        await application.StartAsync().WaitAsync(Timeout);

        Global.Log(source, LogType.Error, "an error");
        Global.Log(source, LogType.Warning, "a warning");
        Global.Log(source, LogType.Debug, "a debug entry");

        await application.StopAsync().WaitAsync(Timeout);
        Global.Log(source, LogType.Error, "after stop");

        var category = "Esiur." + source.Replace(':', '.');
        var entries = capture.Entries.Where(entry => entry.Category == category).ToArray();

        Assert.Equal(
            new[]
            {
                (LogLevel.Error, "an error"),
                (LogLevel.Warning, "a warning"),
                (LogLevel.Debug, "a debug entry"),
            },
            entries.Select(entry => (entry.Level, entry.Message)).ToArray());
    }

    [Fact]
    public async Task SystemLog_IsNotForwarded_WhenTurnedOff()
    {
        var capture = new CapturingLoggerProvider();
        var source = "LogBridgeOff" + Guid.NewGuid().ToString("N");
        await using var application = Build(capture, forward: false);

        await application.StartAsync().WaitAsync(Timeout);
        Global.Log(source, LogType.Error, "an error");
        await application.StopAsync().WaitAsync(Timeout);

        Assert.DoesNotContain(capture.Entries, entry => entry.Category == "Esiur." + source);
    }

    static WebApplication Build(CapturingLoggerProvider capture, bool forward)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Development,
        });

        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Trace);
        builder.Logging.AddProvider(capture);

        builder.Services.AddEsiur(esiur => esiur
            .AddMemoryStore("sys")
            .AllowAnonymous()
            .ForwardSystemLog(forward));

        var application = builder.Build();
        application.UseWebSockets();
        application.MapEsiur("/ep");
        return application;
    }

    sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<(string Category, LogLevel Level, string Message)> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(this, categoryName);

        public void Dispose()
        {
        }

        sealed class CapturingLogger(CapturingLoggerProvider provider, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
                => provider.Entries.Enqueue((category, logLevel, formatter(state, exception)));
        }
    }
}
