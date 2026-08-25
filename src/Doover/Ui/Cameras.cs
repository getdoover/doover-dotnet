using System.Text.Json.Nodes;
using Doover.Utils;

namespace Doover.Ui;

/// <summary>
/// A live camera stream view (pydoover <c>ui.CameraLiveView</c>, type
/// <c>uiCameraLiveView</c>). pydoover defaults the display name to
/// <c>"Live View"</c>.
/// </summary>
public sealed class CameraLiveView : UiElement<CameraLiveView>
{
    public CameraLiveView(string cameraName, string streamName, bool allowPtzControl)
        : this("Live View", cameraName, streamName, allowPtzControl)
    {
    }

    /// <summary>pydoover's <c>display_name=</c> keyword (the element name derives from it).</summary>
    public CameraLiveView(
        string displayName,
        string cameraName,
        string streamName,
        bool allowPtzControl)
        : base(displayName, showActivity: true)
    {
        CameraName = cameraName;
        StreamName = streamName;
        AllowPtzControl = allowPtzControl;
    }

    public string CameraName { get; set; }

    public string StreamName { get; set; }

    /// <summary>Emitted as <c>ptzControl</c>.</summary>
    public bool AllowPtzControl { get; set; }

    /// <summary>pydoover initializes these empty; mutate them for dynamic UIs.</summary>
    public JsonArray Presets { get; } = [];

    public JsonNode? ActivePreset { get; set; }

    public override JsonObject ToJson()
    {
        var json = BaseJson("uiCameraLiveView");
        json["cameraName"] = CameraName;
        json["streamName"] = StreamName;
        json["ptzControl"] = AllowPtzControl;
        CameraTail(json, Presets, ActivePreset);
        return json;
    }

    /// <summary>
    /// The shared camera tail: <c>presets</c> (always, an array) and
    /// <c>activePreset</c> (always, <c>null</c> unless set) — pydoover emits both
    /// unconditionally.
    /// </summary>
    internal static void CameraTail(JsonObject json, JsonArray presets, JsonNode? activePreset)
    {
        json["presets"] = JsonUtil.Clone(presets);
        json["activePreset"] = JsonUtil.Clone(activePreset);
    }
}

/// <summary>
/// A camera history browser (pydoover <c>ui.CameraHistory</c>, type
/// <c>uiCameraHistory</c>; <c>ptzControl</c> is hard-coded <c>true</c>).
/// pydoover defaults the display name to <c>"History"</c>.
/// </summary>
public sealed class CameraHistory : UiElement<CameraHistory>
{
    public CameraHistory(string cameraName) : this("History", cameraName)
    {
    }

    /// <summary>pydoover's <c>display_name=</c> keyword.</summary>
    public CameraHistory(string displayName, string cameraName)
        : base(displayName, showActivity: true)
    {
        CameraName = cameraName;
    }

    public string CameraName { get; set; }

    public JsonArray Presets { get; } = [];

    public JsonNode? ActivePreset { get; set; }

    public override JsonObject ToJson()
    {
        var json = BaseJson("uiCameraHistory");
        json["cameraName"] = CameraName;
        json["ptzControl"] = true;
        CameraLiveView.CameraTail(json, Presets, ActivePreset);
        return json;
    }
}
