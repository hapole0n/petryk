#pragma warning disable WPF0001 // ThemeMode (Fluent) is still marked experimental; it gives the native Windows 11 controls.
using System.Windows;
using ClaudePetryk.Audio;
using ClaudePetryk.Infrastructure;

namespace ClaudePetryk.UI;

/// <summary>A simple form over settings.json. Save writes it atomically, raises <see cref="Saved"/> and closes; Cancel or Esc discards.</summary>
public partial class SettingsWindow : Window
{
    private readonly string _path;
    private readonly SettingsForm _form;

    /// <param name="listDevices">The active capture devices; <see cref="CaptureDevices.ListActive"/> by default (tests stub it).</param>
    public SettingsWindow(string? settingsPath = null, Func<IReadOnlyList<CaptureDevice>>? listDevices = null)
    {
        _path = settingsPath ?? AppPaths.SettingsFile;
        _form = SettingsForm.From(AppSettings.Load(_path), ListDevices(listDevices ?? CaptureDevices.ListActive));
        ThemeMode = ThemeMode.System;
        InitializeComponent();
        DataContext = _form;
        SaveButton.Click += (_, _) => OnSave();
        OpenJsonButton.Click += (_, _) =>
        {
            if (File.Exists(_path) || TrySave(AppSettings.Load(_path))) // a first run has no file yet: write the defaults
                Shell.OpenTextFile(_path);
        };
        OpenLogsButton.Click += (_, _) => Shell.OpenFolder(AppPaths.LogsDir);
    }

    /// <summary>Raised after a successful save, with the settings as written.</summary>
    public event Action<AppSettings>? Saved;

    private void OnSave()
    {
        var settings = AppSettings.Load(_path); // fresh from disk: keys the form does not show keep their (hand-edited) values
        _form.ApplyTo(settings);
        if (!TrySave(settings))
            return;
        Saved?.Invoke(settings);
        Close();
    }

    /// <summary>On the thread pool, at most 2 s: a hung audio service must not hang the widget's UI thread with it.</summary>
    private static IReadOnlyList<CaptureDevice> ListDevices(Func<IReadOnlyList<CaptureDevice>> list)
    {
        var listing = Task.Run(list);
        try
        {
            if (listing.Wait(TimeSpan.FromSeconds(2)))
                return listing.Result;
            Log.Warn("Listing the capture devices took longer than 2 s: the settings open without them");
        }
        catch (AggregateException e) // Core Audio failed: the form still opens, with "Automatic" (and a saved device) only
        {
            Log.Warn($"Listing the capture devices failed: {e.InnerException?.Message}");
        }
        return [];
    }

    private bool TrySave(AppSettings settings)
    {
        try
        {
            settings.Save(_path);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Saving {_path} failed: {e.Message}");
            MessageBox.Show(this, $"Could not save the settings:\n{e.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }
}
