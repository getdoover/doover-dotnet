using System.Reflection;
using System.Text.Json.Nodes;
using Doover.Utils;

namespace Doover.Ui;

/// <summary>
/// The root-node literals of a pydoover <c>ui.UI</c> subclass — the
/// <c>__init_subclass__(display_name=…, hidden=…, position=…, default_open=…,
/// icon=…, colour=…)</c> parameters. The defaults reproduce pydoover's verbatim,
/// <c>$config.app()</c> templates included.
/// </summary>
public sealed class UiApplicationInfo
{
    public JsonNode? DisplayName { get; set; } = "$config.app().APP_DISPLAY_NAME";

    /// <summary>
    /// pydoover's <c>UI.__init_subclass__</c> appends <c>":boolean:false"</c> to
    /// any string <c>hidden</c>. Its default used to be
    /// <c>"$config.app().hidden:boolean:false"</c>, which came out with a doubled
    /// suffix; it now points at the <c>interpreter_hidden</c> config key, so the
    /// exported reference carries exactly one suffix.
    /// </summary>
    public JsonNode? Hidden { get; set; } = "$config.app().interpreter_hidden:boolean:false";

    /// <summary>
    /// Whether the application spans the full width of the interpreter. Resolves
    /// against the <c>interpreter_full_width</c> config key, and takes the same
    /// <c>":boolean:false"</c> suffix as <see cref="Hidden"/> — it has never had
    /// that key's doubled-suffix history.
    /// </summary>
    public JsonNode? FullWidth { get; set; } = "$config.app().interpreter_full_width:boolean:false";

    public JsonNode? Position { get; set; } = "$config.app().dv_app_position:number:100";

    public JsonNode? DefaultOpen { get; set; } = "$config.app().dv_app_default_open:boolean";

    public JsonNode? Icon { get; set; }

    public JsonNode? Colour { get; set; }
}

/// <summary>
/// A declarative UI — the counterpart of a pydoover <c>ui.UI</c> subclass.
/// Derive from it and declare element properties; the base collects them in
/// declaration order.
/// <code>
/// public sealed class MyUi : UiTree
/// {
///     public MyUi(MyTags tags)
///     {
///         Level = new NumericVariable("Level").WithUnits("%").WithValue(tags.Level);
///         Pump = new Switch("Pump");
///     }
///
///     public NumericVariable Level { get; }
///     public Switch Pump { get; }
/// }
/// </code>
/// <para>
/// Unlike the config and tags classes, the elements are constructed by the app —
/// they reference tags, so there is nothing an attribute could say that the
/// constructor doesn't say better.
/// </para>
/// </summary>
public abstract class UiTree
{
    /// <summary>
    /// pydoover's <c>Element.__global_position_counter</c> starts at 50 and is
    /// pre-incremented, so the first declared element gets position 51.
    /// </summary>
    private const long PositionCounterStart = 50;

    private IReadOnlyList<UiElement>? _children;

    /// <summary>The elements in declaration (property) order.</summary>
    public IReadOnlyList<UiElement> Children => _children ??= CollectChildren();

    /// <summary>
    /// Override to build the child list by hand instead of by reflection —
    /// useful for a UI whose elements are generated rather than declared.
    /// </summary>
    protected virtual IReadOnlyList<UiElement> CollectChildren() =>
        GetType()
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.GetIndexParameters().Length == 0)
            .Where(p => typeof(UiElement).IsAssignableFrom(p.PropertyType))
            .OrderBy(p => p.MetadataToken)
            .Select(p => (UiElement?)p.GetValue(this))
            .OfType<UiElement>()
            .ToList();

    /// <summary>The root-node literals; override to change the application node.</summary>
    public virtual UiApplicationInfo ApplicationInfo { get; } = new();

    /// <summary>
    /// Assign positions 51, 52, 53, … to elements without a declared position —
    /// reproducing pydoover's global position counter (which increments per
    /// constructed element whether or not an explicit position was given)
    /// deterministically.
    /// <para>
    /// Container children are visited depth-first <em>before</em> their
    /// container, because pydoover constructs them first (they are constructor
    /// arguments). Idempotent.
    /// </para>
    /// <para>
    /// Note pydoover's <c>Container.add_children</c> has its own 101-based
    /// fallback counter, but it only applies to children whose position is
    /// <em>falsy</em> (an explicit <c>position=None</c>/<c>position=0</c>) — the
    /// global counter has already stamped everything else — so it is not
    /// replicated here.
    /// </para>
    /// </summary>
    public void AssignPositions()
    {
        var counter = PositionCounterStart;
        foreach (var child in Children)
        {
            AssignPositionsDepthFirst(child, ref counter);
        }
    }

    private static void AssignPositionsDepthFirst(UiElement element, ref long counter)
    {
        foreach (var child in element.NestedChildren)
        {
            AssignPositionsDepthFirst(child, ref counter);
        }

        counter++;
        element.SetPositionIfUnset(counter);
    }

    /// <summary>
    /// Every command-accepting element name, recursing into containers —
    /// pydoover <c>UI.get_interactions()</c> (names only).
    /// </summary>
    public IReadOnlyList<string> InteractionNames()
    {
        var names = new List<string>();
        foreach (var child in Children)
        {
            Collect(child, names);
        }

        return names;

        static void Collect(UiElement element, List<string> into)
        {
            if (element.IsInteraction)
            {
                into.Add(element.Name);
            }

            foreach (var child in element.NestedChildren)
            {
                Collect(child, into);
            }
        }
    }

    /// <summary>Find an element by name, recursing into containers.</summary>
    public UiElement? Find(string name)
    {
        foreach (var child in Children)
        {
            if (Search(child, name) is { } found)
            {
                return found;
            }
        }

        return null;

        static UiElement? Search(UiElement element, string name)
        {
            if (element.Name == name)
            {
                return element;
            }

            foreach (var child in element.NestedChildren)
            {
                if (Search(child, name) is { } found)
                {
                    return found;
                }
            }

            return null;
        }
    }

    /// <summary>
    /// Build the root <c>uiApplication</c> node exactly like pydoover
    /// <c>UI.to_schema(resolve_config=False)</c> (as used by <c>UI.export</c> —
    /// note pydoover's export does <em>not</em> run <c>setup()</c>). Call
    /// <see cref="AssignPositions"/> first so unset positions are assigned.
    /// </summary>
    public JsonObject ToSchema()
    {
        var info = ApplicationInfo;
        var json = new JsonObject
        {
            ["displayString"] = JsonUtil.Clone(info.DisplayName),
            ["hidden"] = JsonUtil.Clone(info.Hidden),
            ["fullWidth"] = JsonUtil.Clone(info.FullWidth),
            ["position"] = JsonUtil.Clone(info.Position),
            ["icon"] = JsonUtil.Clone(info.Icon),
            ["colour"] = JsonUtil.Clone(info.Colour),
            ["defaultOpen"] = JsonUtil.Clone(info.DefaultOpen),
            ["type"] = "uiApplication",
            ["name"] = "$config.app().APP_KEY",
        };

        var children = new JsonObject();
        foreach (var child in Children)
        {
            children[child.Name] = child.ToJson();
        }

        json["children"] = children;
        return json;
    }
}

/// <summary>
/// The UI of an application that has none — the C# stand-in for doover-rs'
/// <c>type Ui = ()</c>. With no children the runtime publishes nothing to
/// <c>ui_state</c>, matching pydoover.
/// </summary>
public sealed class NoUi : UiTree
{
    protected override IReadOnlyList<UiElement> CollectChildren() => [];
}
