using System.Windows.Input;
using HwSoundMix.App.Core;

namespace HwSoundMix.App.Input;

internal enum FocusedUiKind
{
    None,
    TextInput,
    Cell,
    SourceHeader,
    DestinationHeader,
    AddSourceButton,
    AddDestinationButton,
    OverlayAutoReduceToggle,
    OverlayThemeOption,
    OverlayOther,
    HeaderControl,
    FooterControl,
    Other
}

internal readonly record struct FocusedUiTarget(FocusedUiKind Kind, int PrimaryId = 0, int SecondaryId = 0);

internal enum RoutedKeyActionKind
{
    None,
    Swallow,
    StopAll,
    CloseOverlay,
    MoveOverlayTab,
    ToggleOverlayAutoReduce,
    SelectOverlayThemeOption,
    Undo,
    MoveTableFocus,
    OpenHeaderMenu,
    BeginHeaderRename,
    TableShortcut,
    RegionTab
}

internal readonly record struct RoutedKeyAction(
    RoutedKeyActionKind Kind,
    string? ShortcutKey = null,
    bool Shift = false,
    bool Ctrl = false,
    ArrowDirection Arrow = ArrowDirection.Right,
    int TargetPrimaryId = 0,
    int TargetSecondaryId = 0)
{
    public static RoutedKeyAction None => new(RoutedKeyActionKind.None);
    public static RoutedKeyAction Swallow => new(RoutedKeyActionKind.Swallow);
}

/// <summary>
/// Pure keyboard routing rules shared by MainWindow and automated unit tests.
/// Decides actions strictly from the actually focused UI control.
/// </summary>
internal static class TableKeyboardRouter
{
    /// <summary>
    /// Checks Ctrl+Shift+S, also inspecting ImeProcessedKey so emergency stop works during Japanese IME composition.
    /// Other keys must NOT unwrap ImeProcessedKey so Enter/Escape continue to control IME composition.
    /// </summary>
    public static bool IsEmergencyStopKey(Key key, Key imeProcessedKey, bool ctrl, bool shift)
    {
        if (!ctrl || !shift)
            return false;

        Key resolved = key == Key.ImeProcessed ? imeProcessedKey : key;
        return resolved == Key.S;
    }

    public static RoutedKeyAction RouteKeyDown(
        Key key,
        bool ctrl,
        bool shift,
        FocusedUiTarget actualFocus,
        AppMode mode,
        OverlayKind overlayKind,
        bool isSaveAsOverlayOpen,
        bool isRepeat = false,
        Key imeProcessedKey = Key.None)
    {
        // Emergency stop always works (even on key repeat, during IME composition, or inside overlays) except in Error mode.
        if (IsEmergencyStopKey(key, imeProcessedKey, ctrl, shift))
        {
            return mode == AppMode.Error
                ? RoutedKeyAction.None
                : new RoutedKeyAction(RoutedKeyActionKind.StopAll, "S", Shift: true, Ctrl: true);
        }

        // While SaveAs overlay is open: Esc closes, Tab cycles within overlay/stops, TextInput keeps text keys.
        if (isSaveAsOverlayOpen)
        {
            if (key == Key.Escape)
                return isRepeat ? RoutedKeyAction.Swallow : new RoutedKeyAction(RoutedKeyActionKind.CloseOverlay);
            if (key == Key.Tab)
                return new RoutedKeyAction(RoutedKeyActionKind.MoveOverlayTab, Shift: shift);
            return RoutedKeyAction.None;
        }

        // During any TextBox editing (e.g., inline rename): never intercept text or IME keys.
        if (actualFocus.Kind == FocusedUiKind.TextInput)
            return RoutedKeyAction.None;

        // While Add/Reselect/Settings overlay is open:
        if (overlayKind != OverlayKind.None)
        {
            if (key == Key.Escape)
                return isRepeat ? RoutedKeyAction.Swallow : new RoutedKeyAction(RoutedKeyActionKind.CloseOverlay);

            if (key == Key.Tab)
                return new RoutedKeyAction(RoutedKeyActionKind.MoveOverlayTab, Shift: shift);

            // Space toggles AutoReduce only when the toggle itself has focus; swallow key repeats so Button does not toggle repeatedly.
            if (key == Key.Space &&
                overlayKind == OverlayKind.Settings &&
                actualFocus.Kind == FocusedUiKind.OverlayAutoReduceToggle)
            {
                return isRepeat
                    ? RoutedKeyAction.Swallow
                    : new RoutedKeyAction(RoutedKeyActionKind.ToggleOverlayAutoReduce);
            }

            // Theme mode radio group in Settings: Arrow/Home/End move and select; Space/Enter confirm; repeat swallowed.
            if (overlayKind == OverlayKind.Settings && actualFocus.Kind == FocusedUiKind.OverlayThemeOption)
            {
                int cur = Math.Clamp(actualFocus.PrimaryId, 0, 2);
                int? next = key switch
                {
                    Key.Left or Key.Up => (cur + 2) % 3,
                    Key.Right or Key.Down => (cur + 1) % 3,
                    Key.Home => 0,
                    Key.End => 2,
                    Key.Space or Key.Enter => cur,
                    _ => null
                };
                if (next is int targetIdx)
                {
                    return isRepeat
                        ? RoutedKeyAction.Swallow
                        : new RoutedKeyAction(RoutedKeyActionKind.SelectOverlayThemeOption, TargetPrimaryId: targetIdx);
                }
            }

            // All table shortcuts are blocked while an overlay is open.
            return RoutedKeyAction.None;
        }

        if (mode == AppMode.Error)
            return RoutedKeyAction.None;

        // Ctrl+Z -> Undo (when not editing text); swallow repeats to avoid accidental multi-undo.
        if (ctrl && !shift && key == Key.Z)
            return isRepeat ? RoutedKeyAction.Swallow : new RoutedKeyAction(RoutedKeyActionKind.Undo, "Z", Ctrl: true);

        // Region Tab handling (TopBar <-> single Table stop <-> Footer); repeat allowed.
        if (key == Key.Tab && !ctrl)
        {
            if (actualFocus.Kind is FocusedUiKind.Cell or FocusedUiKind.SourceHeader or FocusedUiKind.DestinationHeader or FocusedUiKind.AddSourceButton or FocusedUiKind.AddDestinationButton)
                return new RoutedKeyAction(RoutedKeyActionKind.RegionTab, Shift: shift);
            return RoutedKeyAction.None;
        }

        // Arrow navigation works only when a table element is focused; repeat allowed.
        bool isInsideTable = actualFocus.Kind is FocusedUiKind.Cell
            or FocusedUiKind.SourceHeader
            or FocusedUiKind.DestinationHeader
            or FocusedUiKind.AddSourceButton
            or FocusedUiKind.AddDestinationButton;

        if (!isInsideTable)
            return RoutedKeyAction.None;

        if (!ctrl && key is Key.Up or Key.Down or Key.Left or Key.Right)
        {
            ArrowDirection dir = key switch
            {
                Key.Up => ArrowDirection.Up,
                Key.Down => ArrowDirection.Down,
                Key.Left => ArrowDirection.Left,
                _ => ArrowDirection.Right
            };
            return new RoutedKeyAction(
                RoutedKeyActionKind.MoveTableFocus,
                Arrow: dir,
                TargetPrimaryId: actualFocus.PrimaryId,
                TargetSecondaryId: actualFocus.SecondaryId);
        }

        // Corner buttons (+音源, +送り先): Space/Enter belong to the Button itself.
        if (actualFocus.Kind is FocusedUiKind.AddSourceButton or FocusedUiKind.AddDestinationButton)
            return RoutedKeyAction.None;

        // Header-only shortcuts: Enter ([...] menu) and F2 (inline rename); swallow key repeats.
        if (actualFocus.Kind is FocusedUiKind.SourceHeader or FocusedUiKind.DestinationHeader)
        {
            if (!ctrl && !shift && key == Key.Enter)
                return isRepeat ? RoutedKeyAction.Swallow : new RoutedKeyAction(RoutedKeyActionKind.OpenHeaderMenu, TargetPrimaryId: actualFocus.PrimaryId);

            if (!ctrl && !shift && key == Key.F2)
                return isRepeat ? RoutedKeyAction.Swallow : new RoutedKeyAction(RoutedKeyActionKind.BeginHeaderRename, TargetPrimaryId: actualFocus.PrimaryId);
        }

        // Map table shortcut keys strictly for the actually focused cell or header.
        string? mapped = key switch
        {
            Key.Space => "Space",
            Key.M => "M",
            Key.K => "K",
            Key.L => "L",
            Key.Delete => "Delete",
            Key.Add => "+",
            Key.Subtract => "-",
            Key.NumPad0 => "0",
            Key.D0 when !shift => "0",
            _ => null
        };

        if (mapped is null)
            return RoutedKeyAction.None;

        // Restrict cell-only shortcuts to Cell, header-only shortcuts to Header.
        if (mapped is "K" or "+" or "-" or "0" && actualFocus.Kind != FocusedUiKind.Cell)
            return RoutedKeyAction.None;

        if (mapped == "Delete" && actualFocus.Kind is not (FocusedUiKind.SourceHeader or FocusedUiKind.DestinationHeader))
            return RoutedKeyAction.None;

        if (mapped == "L" && actualFocus.Kind == FocusedUiKind.SourceHeader)
            return RoutedKeyAction.None;

        if (mapped == "L" && shift && actualFocus.Kind != FocusedUiKind.Cell)
            return RoutedKeyAction.None;

        // Prevent repeated toggles or cascading deletes while a key is held down; '+' and '-' may repeat.
        if (isRepeat && mapped is "Space" or "M" or "K" or "L" or "Delete")
            return RoutedKeyAction.Swallow;

        return new RoutedKeyAction(
            RoutedKeyActionKind.TableShortcut,
            ShortcutKey: mapped,
            Shift: shift,
            Ctrl: ctrl,
            TargetPrimaryId: actualFocus.PrimaryId,
            TargetSecondaryId: actualFocus.SecondaryId);
    }

    public static RoutedKeyAction RouteTextInput(
        string? text,
        FocusedUiTarget actualFocus,
        AppMode mode,
        OverlayKind overlayKind,
        bool isSaveAsOverlayOpen)
    {
        if (isSaveAsOverlayOpen || overlayKind != OverlayKind.None || mode == AppMode.Error)
            return RoutedKeyAction.None;

        if (actualFocus.Kind != FocusedUiKind.Cell || string.IsNullOrEmpty(text))
            return RoutedKeyAction.None;

        string? mapped = text switch
        {
            "+" or "＋" => "+",
            "-" or "－" => "-",
            "0" or "０" => "0",
            _ => null
        };

        if (mapped is null)
            return RoutedKeyAction.None;

        return new RoutedKeyAction(
            RoutedKeyActionKind.TableShortcut,
            ShortcutKey: mapped,
            TargetPrimaryId: actualFocus.PrimaryId,
            TargetSecondaryId: actualFocus.SecondaryId);
    }
}
