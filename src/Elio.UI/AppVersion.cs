namespace Elio.UI;

/// <summary>The version that is running. Elio never asks anyone whether there is a newer one.</summary>
public static class AppVersion
{
    public static Version? Running => typeof(AppVersion).Assembly.GetName().Version;

    /// <summary>The running version as it is shown to people: three numbers, such as "0.1.5".</summary>
    public static string Text => Running is { } version ? $"{version.Major}.{version.Minor}.{Math.Max(0, version.Build)}" : string.Empty;
}
