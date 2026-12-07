namespace RapooControl.Services;

/// <summary>
/// RAPOO_DATA_DIR redirects both roots so release gates never touch the real profile.
/// </summary>
internal static class AppPaths
{
    /// <summary>Window and tray preferences.</summary>
    internal static string DataDirectory => Root(Environment.SpecialFolder.LocalApplicationData);

    /// <summary>Presets and the polling mode, in the folder earlier releases used (%AppData% / ~/.config).</summary>
    internal static string ConfigDirectory => Root(Environment.SpecialFolder.ApplicationData);

    private static string Root(Environment.SpecialFolder folder) => Path.Combine(
        Environment.GetEnvironmentVariable("RAPOO_DATA_DIR") is { Length: > 0 } overrideDir ? overrideDir : Environment.GetFolderPath(folder),
        "rapoo-vt9pro-4k");
}
