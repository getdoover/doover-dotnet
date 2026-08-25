using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Doover;

/// <summary>
/// Where the library's own diagnostics go.
/// <para>
/// It logs to nothing by default — a library that writes to the console
/// uninvited is a nuisance. <see cref="Docker.DooverHost"/> installs a console
/// factory when it runs an app, and a host with its own logging can set
/// <see cref="Factory"/> to route Doover's output alongside everything else.
/// </para>
/// </summary>
public static class DooverLog
{
    private static ILoggerFactory _factory = NullLoggerFactory.Instance;

    /// <summary>
    /// The factory the library creates its loggers from. Set it before starting
    /// an app; loggers already created keep the factory they were built with.
    /// </summary>
    public static ILoggerFactory Factory
    {
        get => _factory;
        set => _factory = value ?? NullLoggerFactory.Instance;
    }

    public static ILogger For<T>() => _factory.CreateLogger(typeof(T).FullName ?? typeof(T).Name);

    public static ILogger For(string category) => _factory.CreateLogger(category);
}
