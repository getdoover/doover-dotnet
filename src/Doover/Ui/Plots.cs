using System.Text.Json.Nodes;

namespace Doover.Ui;

/// <summary>How a device connects (pydoover <c>ui.ConnectionType</c>).</summary>
public enum ConnectionType
{
    Constant,
    Periodic,
    Other,
}

/// <summary>
/// Connection info element (pydoover <c>ui.ConnectionInfo</c>, type
/// <c>uiConnectionInfo</c>).
/// <para>
/// Unlike other elements its serialization is fully custom: only <c>name</c>,
/// <c>type</c>, <c>connectionType</c> and the periodic extras are emitted — no
/// display string, position or other base attributes. The element still consumes
/// a slot of the position counter, exactly like pydoover, where
/// <c>Element.__init__</c> runs regardless.
/// </para>
/// </summary>
public sealed class ConnectionInfo : UiElement
{
    public ConnectionInfo(ConnectionType connectionType)
        : base("Connection Info", showActivity: null)
    {
        // pydoover defaults the name to "connectionInfo" rather than deriving it.
        Name = "connectionInfo";
        Connection = connectionType;
    }

    public ConnectionType Connection { get; set; }

    /// <summary>Expected seconds between connection events (periodic only).</summary>
    public long? ConnectionPeriod { get; set; }

    /// <summary>Expected seconds until the next connection (periodic only).</summary>
    public long? NextConnection { get; set; }

    /// <summary>Show as offline if disconnected for more than this many seconds.</summary>
    public long? OfflineAfter { get; set; }

    /// <summary>Allowed consecutive missed connections (periodic only).</summary>
    public long? AllowedMisses { get; set; }

    public ConnectionInfo WithName(string name)
    {
        ValidateElementName(name);
        Name = name;
        return this;
    }

    /// <summary>
    /// Throws unless the connection type is periodic (pydoover raises
    /// <c>RuntimeError</c> from <c>__init__</c> for the same combination).
    /// </summary>
    public ConnectionInfo WithConnectionPeriod(long seconds)
    {
        RequirePeriodic(nameof(ConnectionPeriod));
        ConnectionPeriod = seconds;
        return this;
    }

    /// <summary>Throws unless the connection type is periodic.</summary>
    public ConnectionInfo WithNextConnection(long seconds)
    {
        RequirePeriodic(nameof(NextConnection));
        NextConnection = seconds;
        return this;
    }

    /// <summary>Allowed for every connection type (pydoover's validation exempts it).</summary>
    public ConnectionInfo WithOfflineAfter(long seconds)
    {
        OfflineAfter = seconds;
        return this;
    }

    /// <summary>Throws unless the connection type is periodic.</summary>
    public ConnectionInfo WithAllowedMisses(long misses)
    {
        RequirePeriodic(nameof(AllowedMisses));
        AllowedMisses = misses;
        return this;
    }

    private void RequirePeriodic(string what)
    {
        if (Connection != ConnectionType.Periodic)
        {
            throw new InvalidOperationException(
                $"connection type must be periodic to set {what}");
        }
    }

    /// <summary>
    /// pydoover <c>ConnectionInfo.to_dict()</c>: <c>name, type, connectionType</c>,
    /// then <c>connectionPeriod</c>/<c>nextConnection</c>/<c>offlineAfter</c>/
    /// <c>allowedMisses</c> when set.
    /// </summary>
    public override JsonObject ToJson()
    {
        var json = new JsonObject
        {
            ["name"] = Name,
            ["type"] = "uiConnectionInfo",
            ["connectionType"] = Connection switch
            {
                ConnectionType.Constant => "constant",
                ConnectionType.Periodic => "periodic",
                _ => "other",
            },
        };

        if (ConnectionPeriod is { } period)
        {
            json["connectionPeriod"] = period;
        }

        if (NextConnection is { } next)
        {
            json["nextConnection"] = next;
        }

        if (OfflineAfter is { } offlineAfter)
        {
            json["offlineAfter"] = offlineAfter;
        }

        if (AllowedMisses is { } misses)
        {
            json["allowedMisses"] = misses;
        }

        return json;
    }
}

/// <summary>
/// A multi-series plot (pydoover <c>ui.Multiplot</c>, type <c>uiMultiPlot</c>).
/// <para>
/// The constructor's title doubles as the display name (pydoover passes it
/// through to <c>Element.__init__</c>), and — matching pydoover, where
/// <c>self.title</c> is never <c>None</c> — the <c>title</c> key is always
/// emitted.
/// </para>
/// </summary>
public sealed class Multiplot : UiElement<Multiplot>
{
    public Multiplot(string title) : base(title, showActivity: true)
    {
        Title = title;
    }

    public IList<Series> Series { get; } = new List<Series>();

    public string Title { get; set; }

    /// <summary><c>earliestDataDate</c>, epoch seconds.</summary>
    public long? EarliestDataTime { get; set; }

    public string? DefaultZoom { get; set; }

    /// <summary><c>"line"</c>, <c>"zone"</c> or <c>"off"</c> (see <see cref="RangeView"/>).</summary>
    public string? DefaultRangeView { get; set; }

    public Multiplot WithSeries(params Series[] series)
    {
        Series.Clear();
        foreach (var entry in series)
        {
            Series.Add(entry);
        }

        return this;
    }

    public Multiplot WithSeries(Series series)
    {
        Series.Add(series);
        return this;
    }

    /// <summary>Earliest time data is available, in whole epoch seconds.</summary>
    public Multiplot WithEarliestDataTime(long epochSeconds)
    {
        EarliestDataTime = epochSeconds;
        return this;
    }

    public Multiplot WithDefaultZoom(string zoom)
    {
        DefaultZoom = zoom;
        return this;
    }

    public Multiplot WithDefaultRangeView(string view)
    {
        DefaultRangeView = view;
        return this;
    }

    /// <summary>
    /// pydoover <c>Multiplot.to_dict()</c>: base keys, <c>series</c> (a map keyed
    /// by series name), <c>defaultZoom?</c>, <c>defaultRangeView?</c>,
    /// <c>title</c> (always), <c>earliestDataDate?</c>.
    /// </summary>
    public override JsonObject ToJson()
    {
        var json = BaseJson("uiMultiPlot");

        var series = new JsonObject();
        foreach (var entry in Series)
        {
            series[entry.Name] = entry.ToJson();
        }

        json["series"] = series;
        AddIfSet(json, "defaultZoom", DefaultZoom);
        AddIfSet(json, "defaultRangeView", DefaultRangeView);
        json["title"] = Title;
        if (EarliestDataTime is { } earliest)
        {
            json["earliestDataDate"] = earliest;
        }

        return json;
    }
}
