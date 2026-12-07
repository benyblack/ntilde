using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;

namespace Ntilde.Shell;

internal static partial class DesktopMotion
{
    internal static readonly TimeSpan LayoutDuration = TimeSpan.FromMilliseconds(230);

    private const uint SpiGetClientAreaAnimation = 0x1042;
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    private const string Gio = "libgio-2.0.so.0";
    private const string GObject = "libgobject-2.0.so.0";
    private const string GLib = "libglib-2.0.so.0";

    // Read on each opening so a preference changed while Ntilde is running applies next time.
    internal static bool ShouldReduceMotion()
    {
        try
        {
            if (OperatingSystem.IsMacOS())
            {
                nint workspace = SendObject(GetObjectiveCClass("NSWorkspace"), RegisterSelector("sharedWorkspace"));
                return workspace == 0 || SendBool(workspace, RegisterSelector("accessibilityDisplayShouldReduceMotion")) != 0;
            }

            if (OperatingSystem.IsWindows())
            {
                return SystemParametersInfo(SpiGetClientAreaAnimation, 0, out int enabled, 0) == 0 || enabled == 0;
            }

            if (OperatingSystem.IsLinux())
            {
                string[]? desktops = Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP")?.Split(':');
                if (desktops?.Contains("KDE", StringComparer.OrdinalIgnoreCase) == true)
                    return KdeReducesMotion();

                return ReadGnomeSetting("org.gnome.desktop.a11y.interface", "reduced-motion", ReadGnomeReducedMotion) == true
                    || ReadGnomeSetting("org.gnome.desktop.interface", "enable-animations",
                        static (settings, key) => GetSettingBoolean(settings, key) == 0) != false;
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or IOException or UnauthorizedAccessException)
        {
            // If the desktop preference can't be read, open the palette immediately.
        }

        return true;
    }

    private static bool KdeReducesMotion()
    {
        string configHome = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        string config = Path.Combine(configHome, "kdeglobals");
        return File.Exists(config) && KdeReducesMotion(File.ReadLines(config));
    }

    internal static bool KdeReducesMotion(IEnumerable<string> lines)
    {
        bool inKdeGroup = false;
        const string key = "AnimationDurationFactor";
        foreach (string line in lines)
        {
            ReadOnlySpan<char> entry = line.AsSpan().Trim();
            if (entry.StartsWith("[", StringComparison.Ordinal))
                inKdeGroup = entry.SequenceEqual("[KDE]");

            int equals = entry.IndexOf('=');
            if (inKdeGroup && equals >= 0 && entry[..equals].Trim().SequenceEqual(key))
            {
                return double.TryParse(entry[(equals + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out double factor)
                    && factor == 0;
            }
        }

        return false;
    }

    private static bool? ReadGnomeSetting(string schemaId, string key, Func<nint, string, bool> read)
    {
        nint source = GetDefaultSchemaSource();
        if (source == 0)
            return null;

        nint schema = LookupSchema(source, schemaId, 1);
        if (schema == 0)
            return null;

        try
        {
            if (SchemaHasKey(schema, key) == 0)
                return null;

            nint settings = NewSettings(schema, 0, 0);
            try
            {
                return read(settings, key);
            }
            finally
            {
                UnrefObject(settings);
            }
        }
        finally
        {
            UnrefSchema(schema);
        }
    }

    private static bool ReadGnomeReducedMotion(nint settings, string key)
    {
        nint value = GetSettingString(settings, key);
        try
        {
            return Marshal.PtrToStringUTF8(value) == "reduce";
        }
        finally
        {
            Free(value);
        }
    }

    [LibraryImport(ObjC, EntryPoint = "objc_getClass", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint GetObjectiveCClass(string name);

    [LibraryImport(ObjC, EntryPoint = "sel_registerName", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint RegisterSelector(string name);

    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
    private static partial nint SendObject(nint receiver, nint selector);

    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
    private static partial byte SendBool(nint receiver, nint selector);

    [LibraryImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int SystemParametersInfo(uint action, uint parameter, out int value, uint flags);

    [LibraryImport(Gio, EntryPoint = "g_settings_schema_source_get_default")]
    private static partial nint GetDefaultSchemaSource();

    [LibraryImport(Gio, EntryPoint = "g_settings_schema_source_lookup", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint LookupSchema(nint source, string id, int recursive);

    [LibraryImport(Gio, EntryPoint = "g_settings_schema_has_key", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int SchemaHasKey(nint schema, string key);

    [LibraryImport(Gio, EntryPoint = "g_settings_schema_unref")]
    private static partial void UnrefSchema(nint schema);

    [LibraryImport(Gio, EntryPoint = "g_settings_new_full")]
    private static partial nint NewSettings(nint schema, nint backend, nint path);

    [LibraryImport(Gio, EntryPoint = "g_settings_get_boolean", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int GetSettingBoolean(nint settings, string key);

    [LibraryImport(Gio, EntryPoint = "g_settings_get_string", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint GetSettingString(nint settings, string key);

    [LibraryImport(GObject, EntryPoint = "g_object_unref")]
    private static partial void UnrefObject(nint instance);

    [LibraryImport(GLib, EntryPoint = "g_free")]
    private static partial void Free(nint memory);
}
