using Avalonia.Headless;
using Avalonia.Input;

namespace Elio.Tests;

/// <summary>
/// Keys that type a character, in a program that asked for keys as escape codes with the Kitty keyboard protocol. On
/// Linux the system may not say what such a key types, and the character then comes as text after the key.
/// </summary>
[Collection(WindowCollection.Name)]
public sealed class TypedCharactersTests(WindowFixture app)
{
    [EngineTheory]
    [InlineData(PhysicalKey.BracketLeft, Key.OemOpenBrackets, "ü", 0)]
    [InlineData(PhysicalKey.BracketLeft, Key.OemOpenBrackets, "ü", 5)]
    [InlineData(PhysicalKey.Semicolon, Key.OemSemicolon, "ö", 5)]
    [InlineData(PhysicalKey.Quote, Key.OemQuotes, "ä", 7)]
    [InlineData(PhysicalKey.Digit2, Key.D2, "é", 5)]
    [InlineData(PhysicalKey.BracketLeft, Key.OemOpenBrackets, "ü", 8)]
    public void ACharacterTheKeyDoesNotName_IsTheOneThatIsTyped(PhysicalKey place, Key key, string types, int flags) => app.Run(window =>
    {
        var transport = new ScriptedTransport();
        ClearScreenWindowTests.WithTerminal(window, transport, new Elio.UI.Terminal.TerminalView(), (_, own) =>
        {
            transport.Say($"\u001b[>{flags}u");
            Assert.Empty(ClearScreenWindowTests.Sent(window, transport));

            own.KeyPress(key, RawInputModifiers.None, place, null);
            own.KeyTextInput(types);
            own.KeyRelease(key, RawInputModifiers.None, place, null);
            Assert.Equal(types, ClearScreenWindowTests.Sent(window, transport));
        });
    });

    [EngineFact]
    public void WithCtrl_AndForKeysThatTypeNothing_TheKeyItselfIsSent() => app.Run(window =>
    {
        var transport = new ScriptedTransport();
        ClearScreenWindowTests.WithTerminal(window, transport, new Elio.UI.Terminal.TerminalView(), (_, own) =>
        {
            transport.Say("\u001b[>5u");
            Assert.Empty(ClearScreenWindowTests.Sent(window, transport));

            own.KeyPress(Key.C, RawInputModifiers.Control, PhysicalKey.C, null);
            Assert.Equal("\u001b[99;5u", ClearScreenWindowTests.Sent(window, transport));
            own.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Assert.Equal("\u001b[27u", ClearScreenWindowTests.Sent(window, transport));
        });
    });
}
