using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Elio.Core;
using Elio.UI;
using Elio.UI.Terminal;

namespace Elio.Tests;

[Collection(WindowCollection.Name)]
public sealed class OutputHighlightSettingsTests(WindowFixture app)
{
    [Fact]
    public void OldSettingsKeepTheBackground()
    {
        var old = JsonSerializer.Deserialize<AppSettings>("""{ "SchemaVersion": 1, "Highlights": [] }""");
        Assert.False(old!.HighlightText);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnUnavailableSchemeDoesNotStopSavingOtherSettings(bool missing) => app.Run(window =>
    {
        AppSettings settings = AppServices.Settings;
        var rules = settings.Highlights;
        bool text = settings.HighlightText;
        string? file = settings.HighlightSchemeFile;
        var active = AppServices.OutputScheme;
        double fontSize = settings.FontSize;
        Directory.CreateDirectory(HighlightSchemes.Folder);
        string path = Path.Combine(HighlightSchemes.Folder, Guid.NewGuid() + ".json");
        try
        {
            settings.Highlights = [new HighlightRule { Pattern = "old", Color = 0x112233 }];
            File.WriteAllText(path, """{"name":"API","rules":[{"keyword":"HTTP","color":"#aabbcc"}]}""");
            _ = window.View.ShowSettingsAsync();
            window.Settle();
            var style = window.Find<ComboBox>("highlight-style", window.Dialogs);
            var input = window.Find<TextBox>("highlights", window.Dialogs);
            Assert.True(input.TranslatePoint(default, style)!.Value.Y >= style.Bounds.Height);
            style.SelectedItem = "API";
            window.Settle();
            Assert.False(input.IsEffectivelyVisible);
            Assert.DoesNotContain("Text to highlight (one per line: #ff5555 error)", WindowDriver.Texts(window.Dialogs));
            var hint = window.Find<TextBlock>("highlight-hint", window.Dialogs);
            Assert.Contains(Path.GetFileName(path), hint.Text);
            Assert.Equal(L.T("{0} · Rules: {1}\nUsing the rules in this file.", Path.GetFileName(path), 1), hint.Text);
            var preview = window.Find<TextBlock>("highlight-preview", window.Dialogs);
            Assert.Contains(preview.Inlines!.OfType<Run>(), r => r.Text == "HTTP"
                && r.Foreground is ISolidColorBrush b && b.Color == Color.FromRgb(0xaa, 0xbb, 0xcc));
            Assert.NotEqual(Path.GetFileName(path), settings.HighlightSchemeFile);

            void Reload(string json)
            {
                File.WriteAllText(path, json);
                style.IsDropDownOpen = true;
                window.Settle();
                style.IsDropDownOpen = false;
            }

            Reload("""{"name":"API"}""");
            Assert.True(input.IsEffectivelyVisible);
            Assert.Equal("#112233 old", input.Text);
            Reload("""{"name":"API","rules":[]}""");
            Assert.False(input.IsEffectivelyVisible);
            Assert.False(preview.IsEffectivelyVisible);
            Reload("""{"name":"API","rules":[{"keyword":"INFO","color":"#aabbcc"}]}""");
            Assert.Contains(preview.Inlines!.OfType<Run>(), r => r.Text == "INFO");
            window.Click(window.Find<Button>("primary", window.Dialogs));
            window.Settle();
            Assert.Equal(Path.GetFileName(path), settings.HighlightSchemeFile);
            Assert.True(AppServices.Appearance.HighlightText);
            Assert.Equal(0xaabbccu, Assert.Single(AppServices.Appearance.Highlights).Color);
            Assert.Equal("old", Assert.Single(settings.Highlights).Pattern);

            _ = window.View.ShowSettingsAsync();
            window.Settle();
            Assert.Empty(window.All<TextBox>("highlights", window.Dialogs));
            if (missing) File.Delete(path);
            else File.WriteAllText(path, """{"rules":[{"regex":"(","color":"#ff0000"}]}""");
            window.Find<TextBox>("size", window.Dialogs).Text = "19";
            window.Click(window.Find<Button>("primary", window.Dialogs));
            window.Settle();
            Assert.Contains(WindowDriver.Texts(window.Dialogs), x => x.Contains(Path.GetFileName(path)));
            Assert.Equal(Path.GetFileName(path), settings.HighlightSchemeFile);
            Assert.Equal(19d, WindowDriver.Saved<AppSettings>("SettingsStore").FontSize);
            Assert.Equal(0xaabbccu, Assert.Single(AppServices.Appearance.Highlights).Color);
            window.Click(window.Find<Button>("primary", window.Dialogs));
            window.Settle();
            _ = window.View.ShowSettingsAsync();
            window.Settle();
            window.Find<ComboBox>("highlight-style", window.Dialogs).SelectedIndex = 0;
            Assert.Equal("#112233 old", window.Find<TextBox>("highlights", window.Dialogs).Text);
            window.Click(window.Find<Button>("primary", window.Dialogs));
            window.Settle();
            Assert.Null(settings.HighlightSchemeFile);
            Assert.False(AppServices.Appearance.HighlightText);
            Assert.Equal(0x112233u, Assert.Single(AppServices.Appearance.Highlights).Color);
        }
        finally
        {
            settings.Highlights = rules;
            settings.HighlightText = text;
            settings.HighlightSchemeFile = file;
            AppServices.OutputScheme = active;
            settings.FontSize = fontSize;
            AppServices.SaveSettings();
            File.Delete(path);
        }
    });

    [Fact]
    public void TextColorUsesTheSameRulesAndOnlyChangesOnSave() => app.Run(window =>
    {
        AppSettings settings = AppServices.Settings;
        var rules = settings.Highlights;
        bool text = settings.HighlightText;
        try
        {
            settings.HighlightText = false;
            settings.Highlights = [new HighlightRule { Pattern = "error", Color = 0xff5555 }];
            AppServices.SaveSettings();
            _ = window.View.ShowSettingsAsync();
            window.Settle();
            var style = window.Find<ComboBox>("highlight-style", window.Dialogs);
            Assert.Equal(0, style.SelectedIndex);
            var sample = window.Find<TextBlock>("highlight-preview", window.Dialogs);
            Assert.Contains(sample.Inlines!.OfType<Run>(), r => r.Text == "ERROR" && r.Background is not null);
            style.SelectedIndex = 1;
            Assert.Equal("#ff5555 error", window.Find<TextBox>("highlights", window.Dialogs).Text);
            Assert.Contains(sample.Inlines!.OfType<Run>(), r => r.Text == "ERROR" && r.Foreground is not null && r.Background is null);
            Assert.False(AppServices.Appearance.HighlightText);
            window.Click(window.Find<Button>("primary", window.Dialogs));
            window.Settle();
            Assert.True(WindowDriver.Saved<AppSettings>("SettingsStore").HighlightText);
            Assert.True(AppServices.Appearance.HighlightText);
            var rule = Assert.Single(AppServices.Appearance.Highlights);
            Assert.Equal(0xff5555u, rule.Color);
            Assert.Matches(rule.Pattern, "ERROR");
        }
        finally
        {
            settings.HighlightText = text;
            settings.Highlights = rules;
            AppServices.SaveSettings();
        }
    });
}
