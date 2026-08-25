using System.Globalization;
using Microsoft.Extensions.Logging;

namespace Doover;

/// <summary>
/// A minimal console <see cref="ILoggerFactory"/>, used by
/// <see cref="Docker.DooverHost"/> when the process has not installed logging of
/// its own.
/// <para>
/// It exists so the library's only package dependency stays
/// <c>Microsoft.Extensions.Logging.Abstractions</c>: an app image that carries
/// nothing but the runtime still gets readable logs, and a host with real
/// logging simply sets <see cref="DooverLog.Factory"/> and never touches this.
/// The format matches what the Python harness prints — timestamp, level, logger,
/// message.
/// </para>
/// </summary>
public sealed class ConsoleLoggerFactory : ILoggerFactory
{
    private static readonly object WriteGate = new();

    public ConsoleLoggerFactory(LogLevel minimumLevel = LogLevel.Information)
    {
        MinimumLevel = minimumLevel;
    }

    public LogLevel MinimumLevel { get; set; }

    public ILogger CreateLogger(string categoryName) => new ConsoleLogger(this, categoryName);

    /// <summary>
    /// Providers are not supported — this factory is the fallback for a process
    /// with no logging configuration, and a process that has one should set
    /// <see cref="DooverLog.Factory"/> instead.
    /// </summary>
    public void AddProvider(ILoggerProvider provider) =>
        throw new NotSupportedException(
            "ConsoleLoggerFactory is a standalone fallback; set DooverLog.Factory to a real "
            + "ILoggerFactory to add providers");

    public void Dispose()
    {
    }

    private sealed class ConsoleLogger : ILogger
    {
        private readonly ConsoleLoggerFactory _factory;
        private readonly string _category;

        internal ConsoleLogger(ConsoleLoggerFactory factory, string category)
        {
            _factory = factory;
            _category = category;
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) =>
            logLevel != LogLevel.None && logLevel >= _factory.MinimumLevel;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            var timestamp = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            var line = $"{timestamp} {Label(logLevel)} {_category}: {formatter(state, exception)}";

            lock (WriteGate)
            {
                var writer = logLevel >= LogLevel.Error ? Console.Error : Console.Out;
                writer.WriteLine(line);
                if (exception is not null)
                {
                    writer.WriteLine(exception);
                }
            }
        }

        private static string Label(LogLevel level) => level switch
        {
            LogLevel.Trace => "trce",
            LogLevel.Debug => "dbug",
            LogLevel.Information => "info",
            LogLevel.Warning => "warn",
            LogLevel.Error => "fail",
            LogLevel.Critical => "crit",
            _ => "none",
        };
    }
}
