using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Server;

namespace Ntilde.McpServer.Tools;

// Source of truth for the field list: src/Ntilde.App/Shell/TerminalSettings.cs
// (PascalCase keys, integer enums; ThemeManager and ActiveTheme are [JsonIgnore]).
// This server has NO ProjectReference to Ntilde.App by design, so the field knowledge
// is hand-mirrored. There is intentionally no reflection drift-guard (an App reference would
// pull in Avalonia); keep this list in sync with TerminalSettings by hand.
[McpServerToolType]
public sealed class SettingsTools
{
    [McpServerTool(Name = "ntilde.get_settings_schema"),
     Description("Returns the schema for Ntilde's settings.json: top-level fields grouped by area (PascalCase keys, integer enums for embedded profiles), types, defaults, and an annotated example. Validates the top-level shape only (embedded profiles are not deep-validated). Use before authoring or editing settings.json.")]
    public static string GetSettingsSchema() =>
        """
        # Ntilde settings.json schema

        Settings are stored at `%LOCALAPPDATA%\ntilde\settings.json` (override dir via
        `NTILDE_APPDATA_ROOT`). The on-disk format uses **PascalCase** field names and
        **integer-valued enums** (for embedded profiles). Every field has a default, so an empty
        object `{}` is valid. This tool/validator covers the top-level fields and the structural
        shape of collections; it does not deep-validate embedded profile entries.

        ## Appearance
        | Field | Type | Notes |
        |-------|------|-------|
        | `FontSize` | number | > 0. Default 14. |
        | `FontFamily` | string | Default "JetBrains Mono NL". |
        | `ThemeName` | string | Default "Default". |
        | `WindowOpacity` | number | 0–1. Default 1.0. |
        | `UiScale` | number | 0.5–3. Default 1.0. Interface scale (zoom) for the app chrome - tabs, sidebars, dialogs, settings - independent of `FontSize`, which only sizes terminal text. The terminal pane sits inside the scaled window, so it grows with this too. The Settings UI offers 80%–200%. |
        | `BlurEffect` | string (enum-like) | e.g. "Acrylic", "Mica", "None". Type-checked only. |
        | `EnableLigatures` | bool | Default false. |
        | `MinimumContrast` | number | 1–21, a WCAG contrast ratio. Default 1 (off). Terminal text below it against its background is lightened or darkened, hue kept, until it reaches it. The Settings UI offers 1–7. |
        | `EnableComplexShaping` | bool | Default true. |
        | `EnableAutomaticBidi` | bool | Infer direction for terminal text without isolate markers. Default false. |
        | `CursorStyle` | string (enum-like) | e.g. "Underline", "Block", "Bar"/"Beam". Type-checked only. |
        | `CursorBlink` | bool | Default true. |
        | `TabStripOrientation` | string (enum-like) | "Horizontal"/"Vertical". Default "Horizontal". Places the tab strip in the title bar (horizontal) or in a left sidebar with per-tab agent status and a last-output preview line (vertical). Type-checked only; unrecognised values behave as "Horizontal". |
        | `VerticalTabStripWidth` | number | Sidebar width in px when `TabStripOrientation` is "Vertical". Default 220; applied clamped to 140–600. |

        ## Behavior
        | Field | Type | Notes |
        |-------|------|-------|
        | `MaxHistory` | integer | >= 0. Default 10000. |
        | `BellAudioEnabled` | bool | Default true. |
        | `BellVisualEnabled` | bool | Default true. |
        | `SmoothScrolling` | bool | Default true. |
        | `AlternateScroll` | bool | Default true. Initial value of DEC mode `?1007` (alternate scroll): on the alternate screen with mouse reporting off, each wheel notch sends one Up/Down cursor key (`ESC O A`/`ESC O B` under application cursor mode, `CSI A`/`CSI B` otherwise), so `less`, `man` and pagers scroll. A program's own `CSI ? 1007 h/l` overrides it until a full reset (RIS); `CSI ? 1007 $ p` reports the effective value. When false, the wheel does nothing there unless a program sets the mode. |
        | `EnableLinkDetection` | bool | Default true. |
        | `EnableKittyKeyboardProtocol` | bool | Default true. Kill switch for the kitty keyboard protocol's disambiguate-escape-codes tier (issue #266). When false, key encoding always falls back to legacy sequences and the `CSI ? u` query always reports flags 0, even if a TUI pushed a flag onto the stack. |
        | `AllowOsc52ClipboardWrite` | bool | Default true. Settings gate for OSC 52 and OSC 5522 clipboard **write** (issue #268). OSC 5522 reads require approval or a one-use paste token. When false, a decoded OSC 52 write is not applied to the system clipboard. OSC 52 **read** (answering a query with real clipboard contents) is never implemented regardless of this setting — queries always get an empty-payload denial reply. |
        | `AllowNativeKittyGraphics` | bool | Default true. Allow native (non-tunneled) kitty graphics APC on Windows, where ConPTY was historically assumed to strip image escapes. When true, capability probes are answered OK and images decode; when false, probes get ERR and images are skipped. The OSC 1339 tunnel is unaffected either way. |
        | `AllowRectangleChecksumReport` | bool | Default false. Answer DECRQCRA (`CSI Pi;Pg;Pt;Pl;Pb;Pr * y`) with `DCS Pi ! ~ XXXX ST`, a 16-bit checksum of the rectangle. Off by default, as in xterm: a one-cell checksum names the character in that cell, so a program can read back the whole screen, including earlier output. Direct panes only. |
        | `AllowTitleReport` | bool | Default false. Answer the window and icon title reports (`CSI 21 t` with `OSC l title ST`, `CSI 20 t` with `OSC L label ST`) with the title or icon name the stream last set. Off by default, as xterm ships them: the reply is typed into the foreground program's input, so a hostile title becomes keystrokes. A title holding a control character is answered empty. Direct panes only. |
        | `WheelLinesPerNotch` | number | > 0 (≤ 0 falls back to 3.0). Default 3.0. |
        | `PaneClosePolicy` | string (enum-like) | e.g. "Confirm", "Force". Type-checked only. |
        | `ShellExitPolicy` | string (enum-like) | "Never"/"Graceful"/"Always". Default "Graceful". What happens to a pane when its shell exits: keep it with a banner, close it on a clean exit, or always close it. "Graceful" closes the pane on exit code 0 only, so closing the last pane of the last tab quits the app the way `exit` does in any terminal. SSH panes ignore this and always keep their reconnect banner. Type-checked only; unrecognised values behave as "Never" (a typo must not be more destructive than the default). |
        | `AgentIndicatorTabRollup` | string (enum-like) | "WritesOnly"/"All". Default "WritesOnly". Which agent attention tiers reach the tab strip. An agent write always shows there, so this only decides whether an agent *read* does too. Type-checked only; unrecognised values behave as "WritesOnly" (a typo must not make the chrome noisier than the default). |
        | `SessionPersistence` | string (enum-like) | "Off"/"KeepOnClose". Default "KeepOnClose". "KeepOnClose" runs shells in a background process (the multiplexer, the `ntilde mux` daemon), so closing the window or a crash does not end them; Ntilde reattaches them on launch. "Off" ends shells when their window closes. SSH tabs keep running on the host only when their connection also turns on "Keep remote sessions running". Applies to new tabs. Type-checked only; unrecognised values behave as "Off". |
        | `QuakeModeEnabled` | bool | Default true. |
        | `GlobalHotkey` | string | Default "Alt+OemTilde". |
        | `ExperimentalNativeSshEnabled` | bool | Default true. |
        | `AgentAccessObserveEnabled` | bool | Default false. Enables the local agent-host observe endpoint (read-only session access for AI agents). |
        | `AgentReplayExportEnabled` | bool | Default false. Sub-gate on top of the observe toggle: allows agents to export a session's recent output as a replay file (output + resizes only, never input). |
        | `AgentAccessActEnabled` | bool | Default false. Separate opt-in on top of observe: allows agents to type into, spawn, and close sessions. SSH sessions additionally require per-profile allowlisting. |
        | `LongCommandNotificationsEnabled` | bool | Default false. In-app toast when a command that ran ≥30s finishes in an unfocused pane. |
        | `Osc9NotificationsEnabled` | bool | Default false. In-app toast for explicit OSC 9, OSC 99 (kitty) and OSC 777 notify desktop-notification sequences (#271) — e.g. an AI CLI pinging that a long task finished. Suppressed while the pane is focused, like `LongCommandNotificationsEnabled`. |
        | `Osc9ProgressReportingEnabled` | bool | Default true. Per-tab progress bar + Windows taskbar progress from OSC 9;4 sequences (#271). Ambient chrome; this is the off switch. |
        | `AutomaticUpdateChecks` | bool | Default **true**. Background update check ~10s after launch, downloading quietly and applying on the next restart the user accepts. Off stops background traffic only — the palette's manual "Check for updates" still works. Ignored entirely unless the app was installed by the Velopack installer (portable zip, winget and dev runs have nothing to update). |

        ## Background
        | Field | Type | Notes |
        |-------|------|-------|
        | `BackgroundImagePath` | string | Default "". |
        | `BackgroundImageOpacity` | number | 0–1. Default 0.5. |
        | `BackgroundImageStretch` | string (enum-like) | "None"/"Fill"/"Uniform"/"UniformToFill". Type-checked only. |

        ## Command Assist
        | Field | Type | Notes |
        |-------|------|-------|
        | `CommandAssistEnabled` | bool | Master flag. Default false. |
        | `CommandAssistHistoryEnabled` | bool | Gates capture + history suggestions only. Default true. |
        | `CommandAssistMaxHistoryEntries` | integer | >= 0. Default 5000. |
        | `CommandAssistPassiveBubbleEnabled` | bool | Passive typing bubble. Default true. |
        | `CommandAssistShellIntegrationEnabled` | bool | Default true. |
        | `CommandAssistPowerShellIntegrationEnabled` | bool | Default true. |

        ## Collections
        | Field | Type | Notes |
        |-------|------|-------|
        | `Keybindings` | object | Command id → chord, e.g. `"new_tab": "Ctrl+Shift+N"`; only the commands the user rebound. |
        | `TabTemplateRules` | array | Tab template rule objects (not deep-validated here). |
        | `Profiles` | array | Terminal profile objects (not deep-validated here). |
        | `DefaultProfileId` | string (GUID) | Must be a valid GUID. |
        | `TitleBarItems` | object | Map of title bar action id → "Pinned"/"Overflow"/"Hidden". Only entries that differ from the catalog default are stored. |
        | `TitleBarOrder` | array | Display order (ids) of the pinned title bar actions. Ids it does not name follow in catalog order. |

        Enum-like string values above are non-authoritative guidance — the runtime parses them
        case-insensitively with fallbacks, so the validator only checks they are strings.

        ## Example
        ```json
        {
          "FontSize": 14,
          "MaxHistory": 10000,
          "FontFamily": "JetBrains Mono NL",
          "ThemeName": "Default",
          "WindowOpacity": 1.0,
          "UiScale": 1.0,
          "BlurEffect": "Acrylic",
          "EnableLigatures": false,
          "EnableComplexShaping": true,
          "EnableAutomaticBidi": false,
          "CursorStyle": "Underline",
          "CursorBlink": true,
          "TabStripOrientation": "Horizontal",
          "VerticalTabStripWidth": 220,
          "BellAudioEnabled": true,
          "BellVisualEnabled": true,
          "SmoothScrolling": true,
          "AlternateScroll": true,
          "EnableLinkDetection": true,
          "EnableKittyKeyboardProtocol": true,
          "AllowOsc52ClipboardWrite": true,
          "AllowNativeKittyGraphics": true,
          "AllowRectangleChecksumReport": false,
          "AllowTitleReport": false,
          "WheelLinesPerNotch": 3.0,
          "PaneClosePolicy": "Confirm",
          "ShellExitPolicy": "Graceful",
          "AgentIndicatorTabRollup": "WritesOnly",
          "SessionPersistence": "KeepOnClose",
          "Keybindings": { "new_tab": "Ctrl+Shift+N" },
          "TabTemplateRules": [],
          "TitleBarItems": { "open_tab_list": "Overflow" },
          "TitleBarOrder": ["new_tab"],
          "BackgroundImagePath": "",
          "BackgroundImageOpacity": 0.5,
          "BackgroundImageStretch": "UniformToFill",
          "QuakeModeEnabled": true,
          "GlobalHotkey": "Alt+OemTilde",
          "CommandAssistEnabled": false,
          "CommandAssistHistoryEnabled": true,
          "CommandAssistMaxHistoryEntries": 5000,
          "CommandAssistPassiveBubbleEnabled": true,
          "CommandAssistShellIntegrationEnabled": true,
          "CommandAssistPowerShellIntegrationEnabled": true,
          "ExperimentalNativeSshEnabled": true,
          "AgentAccessObserveEnabled": false,
          "AgentReplayExportEnabled": false,
          "AgentAccessActEnabled": false,
          "LongCommandNotificationsEnabled": false,
          "Osc9NotificationsEnabled": false,
          "Osc9ProgressReportingEnabled": true,
          "AutomaticUpdateChecks": true,
          "Profiles": [
            { "Id": "00000000-0000-0000-0000-000000000001", "Name": "Command Prompt", "Command": "cmd.exe", "Type": 0 }
          ],
          "DefaultProfileId": "00000000-0000-0000-0000-000000000001"
        }
        ```
        """;

    // internal, not private: SettingsToolsDriftGuardTests reflects over TerminalSettings and pins these
    // lists to it (PR #293 review, non-blocking 6). The lists are hand-mirrored knowledge of a type in
    // another assembly, which is exactly the shape that goes stale silently - CommandAssistAutoHideInAltScreen
    // sat in them as a phantom field after being deleted from TerminalSettings, and nothing failed.
    internal static readonly string[] BoolFields =
    {
        "EnableLigatures", "EnableComplexShaping", "EnableAutomaticBidi", "CursorBlink", "BellAudioEnabled",
        "BellVisualEnabled", "SmoothScrolling", "AlternateScroll", "EnableLinkDetection", "EnableKittyKeyboardProtocol",
        "AllowOsc52ClipboardWrite", "AllowNativeKittyGraphics", "AllowRectangleChecksumReport", "AllowTitleReport",
        "QuakeModeEnabled",
        "CommandAssistEnabled", "CommandAssistHistoryEnabled", "CommandAssistPassiveBubbleEnabled",
        "CommandAssistShellIntegrationEnabled", "CommandAssistPowerShellIntegrationEnabled",
        "ExperimentalNativeSshEnabled", "AgentAccessObserveEnabled", "AgentReplayExportEnabled",
        "AgentAccessActEnabled", "LongCommandNotificationsEnabled",
        "Osc9NotificationsEnabled", "Osc9ProgressReportingEnabled",
        "AutomaticUpdateChecks",
    };

    // Plain + enum-like strings; enum-like values are NOT value-validated (type-check only).
    internal static readonly string[] StringFields =
    {
        "FontFamily", "ThemeName", "BackgroundImagePath", "GlobalHotkey",
        "BlurEffect", "CursorStyle", "PaneClosePolicy", "ShellExitPolicy", "AgentIndicatorTabRollup",
        "SessionPersistence", "BackgroundImageStretch", "TabStripOrientation",
    };

    internal static readonly string[] ArrayFields = { "Profiles", "TabTemplateRules", "TitleBarOrder" };

    // Every recognized top-level field (union of all groups). Source of truth: TerminalSettings.cs.
    internal static readonly HashSet<string> KnownFields = new(StringComparer.Ordinal)
    {
        "FontSize", "MaxHistory", "FontFamily", "ThemeName", "WindowOpacity", "UiScale", "BlurEffect",
        "EnableLigatures", "EnableComplexShaping", "EnableAutomaticBidi", "MinimumContrast", "CursorStyle", "CursorBlink", "TabStripOrientation", "VerticalTabStripWidth",
        "BellAudioEnabled", "BellVisualEnabled", "SmoothScrolling", "AlternateScroll", "EnableLinkDetection",
        "EnableKittyKeyboardProtocol", "AllowOsc52ClipboardWrite", "AllowNativeKittyGraphics", "AllowRectangleChecksumReport", "AllowTitleReport",
        "WheelLinesPerNotch", "PaneClosePolicy", "ShellExitPolicy", "AgentIndicatorTabRollup", "SessionPersistence",
        "Keybindings", "TabTemplateRules",
        "BackgroundImagePath", "BackgroundImageOpacity", "BackgroundImageStretch",
        "QuakeModeEnabled", "GlobalHotkey", "CommandAssistEnabled", "CommandAssistHistoryEnabled",
        "CommandAssistMaxHistoryEntries", "CommandAssistPassiveBubbleEnabled",
        "CommandAssistShellIntegrationEnabled", "CommandAssistPowerShellIntegrationEnabled",
        "ExperimentalNativeSshEnabled", "AgentAccessObserveEnabled", "AgentReplayExportEnabled",
        "AgentAccessActEnabled", "LongCommandNotificationsEnabled",
        "Osc9NotificationsEnabled", "Osc9ProgressReportingEnabled",
        "AutomaticUpdateChecks",
        "Profiles", "DefaultProfileId", "TitleBarItems", "TitleBarOrder",
    };

    [McpServerTool(Name = "ntilde.validate_settings_json"),
     Description("Validates a Ntilde settings.json string (the top-level shape). Reports wrong field types, out-of-range numerics, a malformed DefaultProfileId GUID, malformed collection shapes, and warns on unknown fields and any stray Password. Embedded profiles are not deep-validated. An empty object {} is valid (every setting has a default).")]
    public static string ValidateSettingsJson(
        [Description("The settings.json document to validate.")] string settingsJson)
    {
        if (string.IsNullOrWhiteSpace(settingsJson))
        {
            return "INVALID: empty input — expected a settings JSON object.";
        }

        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(settingsJson);
            root = doc.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            return $"INVALID: not valid JSON — {ex.Message}";
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            return $"INVALID: top-level value must be a JSON object, but was {root.ValueKind}.";
        }

        var errors = new List<string>();
        var warnings = new List<string>();

        foreach (var field in BoolFields)
        {
            RequireBool(root, field, errors);
        }
        foreach (var field in StringFields)
        {
            RequireString(root, field, errors);
        }
        foreach (var field in ArrayFields)
        {
            RequireArray(root, field, errors);
        }

        // Numbers with ranges.
        CheckNumber(root, "FontSize", v => v > 0, "must be > 0", errors);
        CheckNumber(root, "WindowOpacity", v => v >= 0 && v <= 1, "must be between 0 and 1", errors);
        CheckNumber(root, "MinimumContrast", v => v >= 1 && v <= 21, "must be between 1 (off) and 21", errors);
        CheckNumber(root, "UiScale", v => v >= 0.5 && v <= 3, "must be between 0.5 and 3", errors);
        CheckNumber(root, "BackgroundImageOpacity", v => v >= 0 && v <= 1, "must be between 0 and 1", errors);
        CheckNumber(root, "VerticalTabStripWidth", v => v >= 140 && v <= 600, "must be between 140 and 600", errors);

        // WheelLinesPerNotch: a non-number is an error; <= 0 is only a warning (runtime falls back).
        if (root.TryGetProperty("WheelLinesPerNotch", out var wheelEl))
        {
            if (wheelEl.ValueKind != JsonValueKind.Number || !wheelEl.TryGetDouble(out var wheel))
            {
                errors.Add($"Field 'WheelLinesPerNotch' must be a number, but was {wheelEl.ValueKind}.");
            }
            else if (wheel <= 0)
            {
                warnings.Add("Field 'WheelLinesPerNotch' is <= 0; the runtime falls back to 3.0.");
            }
        }

        // Integers with min.
        RequireIntMin(root, "MaxHistory", 0, errors);
        RequireIntMin(root, "CommandAssistMaxHistoryEntries", 0, errors);

        // DefaultProfileId: GUID string. A non-GUID breaks deserialization of the whole file.
        if (root.TryGetProperty("DefaultProfileId", out var idEl))
        {
            if (idEl.ValueKind != JsonValueKind.String)
            {
                errors.Add($"Field 'DefaultProfileId' must be a string GUID, but was {idEl.ValueKind}.");
            }
            else if (!Guid.TryParse(idEl.GetString(), out _))
            {
                errors.Add("Field 'DefaultProfileId' must be a valid GUID; an unparseable value makes the store fail to load settings.json.");
            }
        }

        // Keybindings: object of string -> string.
        if (root.TryGetProperty("Keybindings", out var kbEl))
        {
            if (kbEl.ValueKind != JsonValueKind.Object)
            {
                errors.Add($"Field 'Keybindings' must be a JSON object (string -> string), but was {kbEl.ValueKind}.");
            }
            else
            {
                foreach (var entry in kbEl.EnumerateObject())
                {
                    if (entry.Value.ValueKind != JsonValueKind.String)
                    {
                        errors.Add($"Keybindings['{entry.Name}'] must be a string, but was {entry.Value.ValueKind}.");
                    }
                }
            }
        }

        // TitleBarItems: object of string -> string (action id -> "Pinned"/"Overflow"/"Hidden").
        // Values are not validated against the enum here — an unrecognized value falls back to the
        // catalog default at load time rather than failing, same posture as the other enum-like fields.
        if (root.TryGetProperty("TitleBarItems", out var tbEl))
        {
            if (tbEl.ValueKind != JsonValueKind.Object)
            {
                errors.Add($"Field 'TitleBarItems' must be a JSON object (string -> string), but was {tbEl.ValueKind}.");
            }
            else
            {
                foreach (var entry in tbEl.EnumerateObject())
                {
                    if (entry.Value.ValueKind != JsonValueKind.String)
                    {
                        errors.Add($"TitleBarItems['{entry.Name}'] must be a string, but was {entry.Value.ValueKind}.");
                    }
                }
            }
        }

        // TitleBarOrder: array of string ids. RequireArray (above) only checks the container is a
        // JSON array; the runtime deserializes this property as List<string> in TerminalSettings,
        // so a non-string element (e.g. [1]) passes the container check but throws at load time,
        // sending settings.json through the corrupt-file backup/default recovery path.
        if (root.TryGetProperty("TitleBarOrder", out var tboEl) && tboEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var (kind, index) in tboEl.EnumerateArray().Select((element, i) => (element.ValueKind, i)))
            {
                if (kind != JsonValueKind.String)
                {
                    errors.Add($"TitleBarOrder[{index}] must be a string, but was {kind}.");
                }
            }
        }

        // Unknown fields + stray Password (top-level only; profiles are not deep-scanned).
        foreach (var prop in root.EnumerateObject())
        {
            if (string.Equals(prop.Name, "Password", StringComparison.OrdinalIgnoreCase))
            {
                warnings.Add($"Field '{prop.Name}' must not appear in settings JSON — passwords are stored in the credential vault, not in settings.");
                continue;
            }

            if (!KnownFields.Contains(prop.Name))
            {
                warnings.Add($"Unknown field '{prop.Name}' (ignored).");
            }
        }

        return Report(errors, warnings);
    }

    private static void RequireBool(JsonElement root, string field, List<string> errors)
    {
        if (root.TryGetProperty(field, out var el)
            && el.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            errors.Add($"Field '{field}' must be a boolean, but was {el.ValueKind}.");
        }
    }

    private static void RequireString(JsonElement root, string field, List<string> errors)
    {
        if (root.TryGetProperty(field, out var el) && el.ValueKind != JsonValueKind.String)
        {
            errors.Add($"Field '{field}' must be a string, but was {el.ValueKind}.");
        }
    }

    private static void RequireArray(JsonElement root, string field, List<string> errors)
    {
        if (root.TryGetProperty(field, out var el) && el.ValueKind != JsonValueKind.Array)
        {
            errors.Add($"Field '{field}' must be a JSON array, but was {el.ValueKind}.");
        }
    }

    private static void CheckNumber(
        JsonElement root, string field, Func<double, bool> inRange, string rangeMsg, List<string> errors)
    {
        if (!root.TryGetProperty(field, out var el))
        {
            return;
        }

        if (el.ValueKind != JsonValueKind.Number || !el.TryGetDouble(out var v))
        {
            errors.Add($"Field '{field}' must be a number, but was {el.ValueKind}.");
            return;
        }

        if (!inRange(v))
        {
            errors.Add($"Field '{field}' value {v} is out of range ({rangeMsg}).");
        }
    }

    private static void RequireIntMin(JsonElement root, string field, int min, List<string> errors)
    {
        if (!root.TryGetProperty(field, out var el))
        {
            return;
        }

        if (el.ValueKind != JsonValueKind.Number)
        {
            errors.Add($"Field '{field}' must be an integer, but was {el.ValueKind}.");
            return;
        }

        if (!el.TryGetInt32(out var v))
        {
            // TryGetInt32 fails both for fractional values and for whole numbers that overflow
            // a 32-bit int; distinguish so the message isn't misleading for large values.
            errors.Add(el.TryGetDouble(out var d) && d % 1 != 0
                ? $"Field '{field}' must be an integer (no decimals)."
                : $"Field '{field}' must be a whole number within the 32-bit integer range.");
            return;
        }

        if (v < min)
        {
            errors.Add($"Field '{field}' value {v} is out of range (>= {min}).");
        }
    }

    private static string Report(List<string> errors, List<string> warnings)
    {
        var sb = new StringBuilder();
        sb.Append(errors.Count == 0 ? "VALID" : "INVALID").Append('\n');
        if (errors.Count > 0)
        {
            sb.Append("\nErrors:\n");
            foreach (var e in errors)
            {
                sb.Append("  - ").Append(e).Append('\n');
            }
        }
        if (warnings.Count > 0)
        {
            sb.Append("\nWarnings:\n");
            foreach (var w in warnings)
            {
                sb.Append("  - ").Append(w).Append('\n');
            }
        }
        return sb.ToString().TrimEnd();
    }
}
