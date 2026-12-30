using Elio.Core;

namespace Elio.Tests;

/// <summary>
/// What a right click in a terminal does for each choice, whether a program holds the mouse, whether Shift is held
/// and whether something is selected. The input space is small, so every combination is listed.
/// </summary>
public sealed class RightClickRulesTests
{
    /// <summary>Every combination of action, program holds the mouse, Shift held and selection present. That is 3 x 2 x 2 x 2 = 24 rows.</summary>
    public static IEnumerable<object[]> AllCombinations()
    {
        foreach (var action in Enum.GetValues<RightClickAction>())
            foreach (var programHasMouse in new[] { false, true })
                foreach (var shiftHeld in new[] { false, true })
                    foreach (var hasSelection in new[] { false, true })
                        yield return [action, programHasMouse, shiftHeld, hasSelection];
    }

    // Feature: right-click-copy-or-paste, Property 1: A program that holds the mouse gets the click
    // Exhaustive instead of generated, because the input space is tiny.
    [Fact]
    public void ProgramHoldingTheMouse_GetsTheClick_ForEveryActionAndSelection()
    {
        var checkedCount = 0;
        foreach (var row in AllCombinations())
        {
            var action = (RightClickAction)row[0];
            var programHasMouse = (bool)row[1];
            var shiftHeld = (bool)row[2];
            var hasSelection = (bool)row[3];
            if (!programHasMouse || shiftHeld) continue;

            Assert.Equal(RightClickOutcome.ReportToProgram,
                RightClickRules.Decide(action, programHasMouse, shiftHeld, hasSelection));
            checkedCount++;
        }

        Assert.Equal(6, checkedCount);
    }

    // Feature: right-click-copy-or-paste, Property 2: Shift gives the click back to Elio
    // Exhaustive instead of generated, because the input space is tiny.
    [Fact]
    public void ShiftWithMouseHeld_MatchesNoProgramHoldingTheMouse_ForEveryActionAndSelection()
    {
        var checkedCount = 0;
        foreach (var row in AllCombinations())
        {
            var action = (RightClickAction)row[0];
            var programHasMouse = (bool)row[1];
            var shiftHeld = (bool)row[2];
            var hasSelection = (bool)row[3];
            if (!programHasMouse || !shiftHeld) continue;

            var expected = RightClickRules.Decide(action, false, shiftHeld, hasSelection);
            Assert.Equal(expected, RightClickRules.Decide(action, programHasMouse, shiftHeld, hasSelection));
            Assert.Equal(RightClickRules.Decide(action, false, !shiftHeld, hasSelection), expected);
            checkedCount++;
        }

        Assert.Equal(6, checkedCount);
    }

    // Feature: right-click-copy-or-paste, Property 3: Show the menu and Paste ignore the selection
    // Exhaustive instead of generated, because the input space is tiny.
    [Fact]
    public void ShowMenuAndPaste_IgnoreTheSelection_WhenNoProgramHoldsTheMouse()
    {
        var checkedCount = 0;
        foreach (var row in AllCombinations())
        {
            var action = (RightClickAction)row[0];
            var programHasMouse = (bool)row[1];
            var shiftHeld = (bool)row[2];
            var hasSelection = (bool)row[3];
            if (programHasMouse || action == RightClickAction.CopyOrPaste) continue;

            var expected = action == RightClickAction.ShowMenu ? RightClickOutcome.ShowMenu : RightClickOutcome.Paste;
            Assert.Equal(expected, RightClickRules.Decide(action, programHasMouse, shiftHeld, hasSelection));
            checkedCount++;
        }

        Assert.Equal(8, checkedCount);
    }

    // Feature: right-click-copy-or-paste, Property 4: Copy or paste picks by selection and never shows the menu
    // Exhaustive instead of generated, because the input space is tiny.
    [Fact]
    public void CopyOrPaste_PicksBySelectionAndNeverShowsTheMenu_WhenNoProgramHoldsTheMouse()
    {
        var checkedCount = 0;
        foreach (var row in AllCombinations())
        {
            var action = (RightClickAction)row[0];
            var programHasMouse = (bool)row[1];
            var shiftHeld = (bool)row[2];
            var hasSelection = (bool)row[3];
            if (programHasMouse || action != RightClickAction.CopyOrPaste) continue;

            var outcome = RightClickRules.Decide(action, programHasMouse, shiftHeld, hasSelection);
            var expected = hasSelection ? RightClickOutcome.CopyAndClear : RightClickOutcome.Paste;
            Assert.Equal(expected, outcome);
            Assert.NotEqual(RightClickOutcome.ShowMenu, outcome);
            checkedCount++;
        }

        Assert.Equal(4, checkedCount);
    }

    // Feature: right-click-copy-or-paste, Property 5: The stored flags and the choice agree both ways
    // Exhaustive instead of generated, because the input space is tiny.
    [Fact]
    public void Of_AfterSet_ReturnsThatAction_ForEveryAction()
    {
        foreach (var action in Enum.GetValues<RightClickAction>())
        {
            var settings = new AppSettings();
            RightClickRules.Set(settings, action);
            Assert.Equal(action, RightClickRules.Of(settings));
        }
    }

    // Feature: right-click-copy-or-paste, Property 5: The stored flags and the choice agree both ways
    [Theory]
    [InlineData(false, false, RightClickAction.ShowMenu)]
    [InlineData(false, true, RightClickAction.ShowMenu)]
    [InlineData(true, false, RightClickAction.Paste)]
    [InlineData(true, true, RightClickAction.CopyOrPaste)]
    public void Of_ReadsTheStoredFlagPair(bool paste, bool copiesSelection, RightClickAction expected)
    {
        var settings = new AppSettings { RightClickPaste = paste, RightClickCopiesSelection = copiesSelection };
        Assert.Equal(expected, RightClickRules.Of(settings));
    }

    // Feature: right-click-copy-or-paste, Property 5: The stored flags and the choice agree both ways
    [Fact]
    public void NewSettings_ShowTheMenu()
    {
        Assert.Equal(RightClickAction.ShowMenu, RightClickRules.Of(new AppSettings()));
    }

    // Feature: right-click-copy-or-paste, Property 5: The stored flags and the choice agree both ways
    [Fact]
    public void Set_WritesTheFlagsForEachAction()
    {
        var settings = new AppSettings();

        RightClickRules.Set(settings, RightClickAction.Paste);
        Assert.True(settings.RightClickPaste);
        Assert.False(settings.RightClickCopiesSelection);

        RightClickRules.Set(settings, RightClickAction.CopyOrPaste);
        Assert.True(settings.RightClickPaste);
        Assert.True(settings.RightClickCopiesSelection);

        RightClickRules.Set(settings, RightClickAction.Paste);
        Assert.True(settings.RightClickPaste);
        Assert.False(settings.RightClickCopiesSelection);

        RightClickRules.Set(settings, RightClickAction.CopyOrPaste);
        RightClickRules.Set(settings, RightClickAction.ShowMenu);
        Assert.False(settings.RightClickPaste);
        Assert.False(settings.RightClickCopiesSelection);
    }
}
