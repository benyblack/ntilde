using Avalonia.Controls;
using Avalonia.Input;
using Ntilde.Shell.Shortcuts;

namespace Ntilde;

public partial class MainWindow
{
    private NativeMenuItem? _macNextTab;
    private NativeMenuItem? _macPreviousTab;

    private void InstallMacTabMenu(TabControl tabs)
    {
        if (!OperatingSystem.IsMacOS()) return;

        var next = new NativeMenuItem("Next Tab");
        var previous = new NativeMenuItem("Previous Tab");
        next.Click += (_, _) => SwitchIfAvailable(reverse: false);
        previous.Click += (_, _) => SwitchIfAvailable(reverse: true);

        var menu = new NativeMenu { Items = { next, previous } };
        menu.NeedsUpdate += (_, _) => next.IsEnabled = previous.IsEnabled = CanSwitch();
        _macNextTab = next;
        _macPreviousTab = previous;
        UpdateMacTabMenuShortcuts();
        NativeMenu.SetMenu(this, new NativeMenu
        {
            Items = { new NativeMenuItem("Tabs") { Menu = menu } }
        });

        bool CanSwitch() => tabs.Items.Count > 1 && tabs.SelectedItem is TabItem && !IsFocusOverlayVisible();

        void SwitchIfAvailable(bool reverse)
        {
            if (CanSwitch()) RunTabCycleShortcut(reverse);
        }
    }

    private void UpdateMacTabMenuShortcuts()
    {
        if (_macNextTab == null || _macPreviousTab == null) return;

        _macNextTab.Gesture = GetNativeTabGesture("next_tab", "Ctrl+Tab");
        _macPreviousTab.Gesture = GetNativeTabGesture("prev_tab", "Ctrl+Shift+Tab");
    }

    private KeyGesture? GetNativeTabGesture(string commandId, string fallback)
    {
        // AppKit runs menu equivalents before key-view navigation gets the Control–Tab chord.
        // Other bindings continue through the window's normal shortcut handling.
        return ShortcutMatcher.TryParse(GetEffectiveShortcutBinding(commandId, fallback), out var key, out var modifiers) &&
            key == Key.Tab && modifiers is KeyModifiers.Control or (KeyModifiers.Control | KeyModifiers.Shift)
            ? new KeyGesture(key, modifiers)
            : null;
    }
}
