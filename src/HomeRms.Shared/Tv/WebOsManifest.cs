using System.Text.Json.Nodes;

namespace HomeRms.Shared.Tv;

/// <summary>
/// Registration manifests for LG webOS (SSAP). The signed one is the well-known "LG Remote App" manifest used by the
/// open-source clients (aiowebostv, lgtvremote-cli); recent firmware blacklists its signature, so registration is
/// retried with the unsigned one. The TV's owner approves the pairing on the TV either way.
/// </summary>
public static class WebOsManifest
{
    private const string Signature =
        "eyJhbGdvcml0aG0iOiJSU0EtU0hBMjU2Iiwia2V5SWQiOiJ0ZXN0LXNpZ25pbmctY2VydCIsInNpZ25hdHVyZVZlcnNpb24iOjF9." +
        "hrVRgjCwXVvE2OOSpDZ58hR+59aFNwYDyjQgKk3auukd7pcegmE2CzPCa0bJ0ZsRAcKkCTJrWo5iDzNhMBWRyaMOv5zWSrthlf7G128qvIlpMT0YNY+n/" +
        "FaOHE73uLrS/g7swl3/qH/BGFG2Hu4RlL48eb3lLKqTt2xKHdCs6Cd4RMfJPYnzgvI4BNrFUKsjkcu+WD4OO2A27Pq1n50cMchmcaXadJhGrOqH5YmHdOCj5NSHzJYrsW0HPlpuAx/" +
        "ECMeIZYDh6RMqaFM2DXzdKX9NmmyqzJ3o/0lkk/N97gfVRLW5hA29yeAwaCViZNCP8iC9aO0q9fQojoa7NQnAtw==";

    private static readonly string[] SignedPermissions =
    [
        "TEST_SECURE", "CONTROL_INPUT_TEXT", "CONTROL_MOUSE_AND_KEYBOARD", "READ_INSTALLED_APPS",
        "READ_LGE_SDX", "READ_NOTIFICATIONS", "SEARCH", "WRITE_SETTINGS", "WRITE_NOTIFICATION_ALERT",
        "CONTROL_POWER", "READ_CURRENT_CHANNEL", "READ_RUNNING_APPS", "READ_UPDATE_INFO",
        "UPDATE_FROM_REMOTE_APP", "READ_LGE_TV_INPUT_EVENTS", "READ_TV_CURRENT_TIME",
    ];

    private static readonly string[] Permissions =
    [
        "LAUNCH", "LAUNCH_WEBAPP", "APP_TO_APP", "CLOSE", "TEST_OPEN", "TEST_PROTECTED", "CONTROL_AUDIO",
        "CONTROL_DISPLAY", "CONTROL_INPUT_JOYSTICK", "CONTROL_INPUT_MEDIA_RECORDING",
        "CONTROL_INPUT_MEDIA_PLAYBACK", "CONTROL_INPUT_TV", "CONTROL_MOUSE_AND_KEYBOARD",
        "CONTROL_INPUT_TEXT", "CONTROL_POWER", "CONTROL_TV_SCREEN", "READ_APP_STATUS",
        "READ_CURRENT_CHANNEL", "READ_INPUT_DEVICE_LIST", "READ_NETWORK_STATE", "READ_RUNNING_APPS",
        "READ_TV_CHANNEL_LIST", "WRITE_NOTIFICATION_TOAST", "READ_POWER_STATE", "READ_COUNTRY_INFO",
        "READ_SETTINGS", "READ_INSTALLED_APPS",
    ];

    private static JsonArray Array(IEnumerable<string> items) => new(items.Select(s => (JsonNode)JsonValue.Create(s)!).ToArray());

    /// <summary>The signed manifest (new instance each call: JSON nodes have a single parent).</summary>
    public static JsonObject Signed() => new()
    {
        ["manifestVersion"] = 1,
        ["appVersion"] = "1.1",
        ["signed"] = new JsonObject
        {
            ["created"] = "20140509",
            ["appId"] = "com.lge.test",
            ["vendorId"] = "com.lge",
            ["localizedAppNames"] = new JsonObject { [""] = "LG Remote App", ["ko-KR"] = "리모컨 앱", ["zxx-XX"] = "ЛГ Rэмotэ AПП" },
            ["localizedVendorNames"] = new JsonObject { [""] = "LG Electronics" },
            ["permissions"] = Array(SignedPermissions),
            ["serial"] = "2f930e2d2cfe083771f68e4fe7bb07",
        },
        ["permissions"] = Array(Permissions),
        ["signatures"] = new JsonArray(new JsonObject { ["signatureVersion"] = 1, ["signature"] = Signature }),
    };

    /// <summary>Without the blacklisted signature: every permission is requested and the TV decides what to grant.</summary>
    public static JsonObject Unsigned() => new()
    {
        ["manifestVersion"] = 1,
        ["appVersion"] = "1.1",
        ["permissions"] = Array(Permissions.Concat(SignedPermissions).Distinct()),
    };
}
