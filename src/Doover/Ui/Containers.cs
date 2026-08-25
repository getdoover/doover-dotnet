using System.Text.Json.Nodes;
using Doover.Tags;
using Doover.Utils;

namespace Doover.Ui;

/// <summary>
/// The shared body of pydoover's container elements. Containers hold children
/// and serialize them as a <c>children</c> map keyed by element name.
/// <para>
/// They participate in a <see cref="UiTree"/> like any other element: the tree's
/// <see cref="UiTree.AssignPositions"/> walks nested children depth-first (children
/// before their container — pydoover's construction order), and the interaction
/// scan recurses into them.
/// </para>
/// <para>
/// Position quirk: pydoover's <c>Container.add_children</c> assigns positions
/// from its own 101-based counter, but only to children whose position is falsy.
/// Since <c>Element.__init__</c> always stamps the global counter, that path only
/// fires for an explicit <c>position=None</c>/<c>position=0</c> and is not
/// replicated here.
/// </para>
/// </summary>
public abstract class Container<TSelf> : UiElement<TSelf>
    where TSelf : Container<TSelf>
{
    private readonly List<UiElement> _children = [];

    protected Container(string displayName) : base(displayName, showActivity: true)
    {
    }

    /// <summary>The element type on the wire, e.g. <c>uiContainer</c>.</summary>
    protected abstract string ElementType { get; }

    public override IReadOnlyList<UiElement> NestedChildren => _children;

    private TSelf Self => (TSelf)this;

    /// <summary>Replace the child list (pydoover's <c>children=</c> argument).</summary>
    public TSelf WithChildren(params UiElement[] children)
    {
        _children.Clear();
        _children.AddRange(children);
        return Self;
    }

    /// <summary>Append one child (builder form of pydoover <c>add_children</c>).</summary>
    public TSelf WithChild(UiElement child)
    {
        _children.Add(child);
        return Self;
    }

    /// <summary>Append children at runtime (pydoover <c>Container.add_children</c>).</summary>
    public void AddChildren(IEnumerable<UiElement> children) => _children.AddRange(children);

    /// <summary>Drop every child (pydoover <c>Container.clear_children</c>).</summary>
    public void ClearChildren() => _children.Clear();

    /// <summary>
    /// Remove children by name, recursing into nested containers (pydoover
    /// <c>Container.remove_children</c>).
    /// </summary>
    public override void RemoveNestedChild(string name)
    {
        _children.RemoveAll(child => child.Name == name);
        foreach (var child in _children)
        {
            child.RemoveNestedChild(name);
        }
    }

    /// <summary>
    /// Serialize children exactly like pydoover <c>Container.to_dict</c>:
    /// <c>{name: child.to_dict()}</c> in insertion order.
    /// </summary>
    protected JsonObject ChildrenJson()
    {
        var json = new JsonObject();
        foreach (var child in _children)
        {
            json[child.Name] = child.ToJson();
        }

        return json;
    }

    /// <summary>The base keys plus <c>children</c> — every container starts here.</summary>
    protected JsonObject ContainerJson()
    {
        var json = BaseJson(ElementType);
        json["children"] = ChildrenJson();
        return json;
    }
}

/// <summary>A plain container for UI elements (pydoover <c>ui.Container</c>, type <c>uiContainer</c>).</summary>
public sealed class Container : Container<Container>
{
    public Container(string displayName) : base(displayName)
    {
    }

    protected override string ElementType => "uiContainer";

    public override JsonObject ToJson() => ContainerJson();
}

/// <summary>
/// A submodule grouping logical components (pydoover <c>ui.Submodule</c>, type
/// <c>uiSubmodule</c>).
/// </summary>
public sealed class Submodule : Container<Submodule>
{
    public Submodule(string displayName) : base(displayName)
    {
    }

    protected override string ElementType => "uiSubmodule";

    /// <summary>
    /// <c>statusString</c>. Setting it to a JSON <c>null</c> is pydoover's
    /// explicit <c>status=None</c>, which survives to the wire — only
    /// <c>NotSet</c> is filtered — so presence is tracked separately.
    /// </summary>
    public JsonNode? Status
    {
        get => _status;
        set
        {
            _status = value;
            HasStatus = true;
        }
    }

    private JsonNode? _status;

    /// <summary>Whether a status was set at all.</summary>
    public bool HasStatus { get; private set; }

    /// <summary>
    /// Only consulted when <see cref="DefaultOpen"/> is unset; emitted inverted
    /// as <c>defaultOpen</c>.
    /// </summary>
    public bool? IsCollapsed { get; set; }

    /// <summary><c>defaultOpen</c> — a bool or a tag reference (pydoover allows both).</summary>
    public UiValue? DefaultOpen { get; set; }

    /// <summary>The submodule's status string.</summary>
    public Submodule WithStatus(string status)
    {
        Status = JsonValue.Create(status);
        return this;
    }

    /// <summary>
    /// Replicate pydoover's explicit <c>status=None</c>, which emits
    /// <c>"statusString": null</c>.
    /// </summary>
    public Submodule WithNullStatus()
    {
        Status = null;
        return this;
    }

    /// <summary>
    /// Whether the submodule starts collapsed — ignored when
    /// <see cref="DefaultOpen"/> is set (pydoover's precedence).
    /// </summary>
    public Submodule WithIsCollapsed(bool isCollapsed)
    {
        IsCollapsed = isCollapsed;
        return this;
    }

    /// <summary><c>defaultOpen</c>: a bool, or a tag reference.</summary>
    public Submodule WithDefaultOpen(UiValue defaultOpen)
    {
        DefaultOpen = defaultOpen;
        return this;
    }

    public Submodule WithDefaultOpen(ITag tag)
    {
        DefaultOpen = UiValue.FromTag(tag);
        return this;
    }

    /// <summary>
    /// pydoover <c>Submodule.to_dict()</c>: base keys + <c>children</c>, then
    /// <c>statusString?</c>, then <c>defaultOpen</c> (from
    /// <see cref="DefaultOpen"/>, else the negation of
    /// <see cref="IsCollapsed"/>).
    /// </summary>
    public override JsonObject ToJson()
    {
        var json = ContainerJson();
        if (HasStatus)
        {
            json["statusString"] = JsonUtil.Clone(Status);
        }

        if (DefaultOpen is { IsMissing: false } open)
        {
            json["defaultOpen"] = open.ToJson();
        }
        else if (DefaultOpen is null && IsCollapsed is { } collapsed)
        {
            json["defaultOpen"] = !collapsed;
        }

        return json;
    }
}

/// <summary>
/// A container rendering its children as tabs (pydoover <c>ui.TabContainer</c>,
/// type <c>uiTabs</c>).
/// </summary>
public sealed class TabContainer : Container<TabContainer>
{
    public TabContainer(string displayName) : base(displayName)
    {
    }

    protected override string ElementType => "uiTabs";

    /// <summary>0-based index of the tab open by default (<c>defaultPage</c>).</summary>
    public long? DefaultPage { get; set; }

    public TabContainer WithDefaultPage(long page)
    {
        DefaultPage = page;
        return this;
    }

    public override JsonObject ToJson()
    {
        var json = ContainerJson();
        if (DefaultPage is { } page)
        {
            json["defaultPage"] = page;
        }

        return json;
    }
}

/// <summary>
/// A remotely-loaded component (pydoover <c>ui.RemoteComponent</c>, type
/// <c>uiRemoteComponent</c>). The component URL lands in the base
/// <c>componentUrl</c> slot; arbitrary extra keys (pydoover's captured
/// <c>**kwargs</c>) are appended after <c>children</c>.
/// </summary>
public sealed class RemoteComponent : Container<RemoteComponent>
{
    public RemoteComponent(string displayName, string componentUrl) : base(displayName)
    {
        ComponentUrl = componentUrl;
    }

    protected override string ElementType => "uiRemoteComponent";

    /// <summary>Extra keys appended by pydoover's <c>res.update(self.kwargs)</c>.</summary>
    public JsonObject Extras { get; } = new();

    /// <summary>
    /// An extra key/value forwarded to the component (pydoover
    /// <c>**kwargs</c>). Re-using a key already emitted replaces its value in
    /// place, exactly like Python's <c>dict.update</c>.
    /// </summary>
    public RemoteComponent WithExtra(string key, JsonNode? value)
    {
        Extras[key] = JsonUtil.Clone(value);
        return this;
    }

    public RemoteComponent WithExtra(string key, string value) =>
        WithExtra(key, JsonValue.Create(value));

    public override JsonObject ToJson()
    {
        var json = ContainerJson();
        foreach (var (key, value) in Extras)
        {
            json[key] = JsonUtil.Clone(value);
        }

        return json;
    }
}
