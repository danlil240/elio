namespace Elio.Core;
/// <summary>What a right click in a terminal is set to do.</summary>
public enum RightClickAction { ShowMenu, Paste, CopyOrPaste }

/// <summary>What one right click does, once the situation is known.</summary>
public enum RightClickOutcome { ReportToProgram, ShowMenu, Paste, CopyAndClear }

/// <summary>
/// The right click choice and what it does. It is kept here, away from the terminal view, so that it can be tested
/// without a window and the rule about programs that hold the mouse lives in one place.
/// </summary>
public static class RightClickRules
{
    /// <summary>
    /// The choice the two stored flags stand for. A copy flag without the paste flag means nothing, so it reads as
    /// the menu, which keeps flags that disagree after a sync from leaving the choice undefined.
    /// </summary>
    public static RightClickAction Of(AppSettings settings)
    {
        if (!settings.RightClickPaste) return RightClickAction.ShowMenu;
        return settings.RightClickCopiesSelection ? RightClickAction.CopyOrPaste : RightClickAction.Paste;
    }

    /// <summary>Stores the choice as the two flags. The paste flag stays on for copy or paste so an older Elio pastes.</summary>
    public static void Set(AppSettings settings, RightClickAction action)
    {
        settings.RightClickPaste = action != RightClickAction.ShowMenu;
        settings.RightClickCopiesSelection = action == RightClickAction.CopyOrPaste;
    }

    /// <summary>
    /// What a right click does. A program that asked for the mouse gets the click, unless Shift is held, which gives
    /// it back to Elio the way it does for the left button. Otherwise copy or paste copies when something is
    /// selected and pastes when nothing is, and never opens the menu.
    /// </summary>
    public static RightClickOutcome Decide(
        RightClickAction action, bool programHasMouse, bool shiftHeld, bool hasSelection)
    {
        if (programHasMouse && !shiftHeld) return RightClickOutcome.ReportToProgram;
        return action switch
        {
            RightClickAction.Paste => RightClickOutcome.Paste,
            RightClickAction.CopyOrPaste => hasSelection ? RightClickOutcome.CopyAndClear : RightClickOutcome.Paste,
            _ => RightClickOutcome.ShowMenu,
        };
    }
}
