using System.Diagnostics;
using System.Text.Json.Nodes;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Tools;
using FlaUI.UIA3;

namespace WinBitTorrent.UiTests;

public sealed class LanguageTests
{
    [UiFact]
    public void SelectingSimplifiedChineseLocalizesMenusAndSettingsAfterRestart()
    {
        var root = Path.Combine(Path.GetTempPath(), "WinBitTorrent-LanguageTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "client-settings.json");
        File.WriteAllText(path, """{"onboarding.completed":true,"ui.language":"en-US","updates.checkOnStartup":false}""");
        var start = new ProcessStartInfo(UiFactAttribute.FindExecutable()!) { UseShellExecute = false };
        start.Environment["WINBITTORRENT_DATA_ROOT"] = root;
        using var automation = new UIA3Automation();
        using var app = Application.Launch(start);
        try
        {
            var settings = OpenSettings(app, automation, "Tools", "Options…");
            var language = FindLanguage(settings, "Language");
            language.Select("简体中文");
            Find(settings, "Apply").AsButton().Invoke();
            Assert.True(Retry.WhileFalse(() => JsonNode.Parse(File.ReadAllText(path))?["ui.language"]?.GetValue<string>() == "zh-CN",
                TimeSpan.FromSeconds(10)).Success);
            app.Kill();
            Assert.True(Retry.WhileFalse(() => app.HasExited, TimeSpan.FromSeconds(10)).Success);

            using var restarted = Application.Launch(start);
            try
            {
                var localizedSettings = OpenSettings(restarted, automation, "工具", "选项…");
                Assert.Equal("简体中文", FindLanguage(localizedSettings, "语言").SelectedItem?.Text);
                Assert.NotNull(Find(localizedSettings, "应用"));
            }
            finally { if (!restarted.HasExited) restarted.Kill(); }
        }
        finally
        {
            if (!app.HasExited) app.Kill();
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    private static Window OpenSettings(Application app, UIA3Automation automation, string tools, string options)
    {
        var main = Retry.WhileNull(() => app.GetMainWindow(automation), TimeSpan.FromSeconds(20)).Result!;
        Find(main, tools).Click();
        Find(main, options).Patterns.Invoke.Pattern.Invoke();
        var mainHandle = main.FrameworkAutomationElement.NativeWindowHandle;
        return Retry.WhileNull(() => app.GetAllTopLevelWindows(automation).FirstOrDefault(window =>
            !window.IsOffscreen && window.FrameworkAutomationElement.NativeWindowHandle != mainHandle),
            TimeSpan.FromSeconds(10)).Result ?? throw new InvalidOperationException("Settings window did not appear.");
    }

    private static ComboBox FindLanguage(Window window, string name)
        => Retry.WhileNull(() => window.FindFirstDescendant(cf => cf.ByControlType(ControlType.ComboBox).And(cf.ByName(name))),
            TimeSpan.FromSeconds(10)).Result?.AsComboBox() ?? throw new InvalidOperationException($"Language selector is missing: {name}");

    private static AutomationElement Find(AutomationElement root, string name)
        => Retry.WhileNull(() => root.FindFirstDescendant(cf => cf.ByName(name)), TimeSpan.FromSeconds(10)).Result
            ?? throw new InvalidOperationException($"Missing UI element: {name}");
}
