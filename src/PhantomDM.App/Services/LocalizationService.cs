using System;
using System.Globalization;
using System.Threading;
using System.Windows;

namespace PhantomDM.App.Services;

/// <summary>
/// Runtime ar/en switching: swaps the merged Strings dictionary and sets
/// FlowDirection + culture. XAML binds with {DynamicResource Str_...} so open
/// windows update live. Numbers/URLs stay LTR via explicit FlowDirection in XAML.
/// </summary>
public sealed class LocalizationService
{
    private ResourceDictionary? _strings;
    private ResourceDictionary? _theme;
    private bool _mergedCleared;

    private void ClearInitialMergedDictionaries()
    {
        // App.xaml merges Dark+en as a design-time/startup fallback; the first
        // runtime apply replaces them so switched theme/language always win.
        if (_mergedCleared) return;
        _mergedCleared = true;
        System.Windows.Application.Current.Resources.MergedDictionaries.Clear();
    }

    public string Language { get; private set; } = "en";
    public string Theme { get; private set; } = "Dark";
    public bool IsRtl => Language == "ar";
    public FlowDirection FlowDirection => IsRtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;

    public event EventHandler? LanguageChanged;
    public event EventHandler? ThemeChanged;

    public void ApplyLanguage(string language)
    {
        ClearInitialMergedDictionaries();
        Language = language == "ar" ? "ar" : "en";
        var uri = new Uri($"pack://application:,,,/Resources/Strings.{Language}.xaml", UriKind.Absolute);
        var dict = new ResourceDictionary { Source = uri };
        var merged = System.Windows.Application.Current.Resources.MergedDictionaries;
        if (_strings is not null) merged.Remove(_strings);
        _strings = dict;
        merged.Add(dict);

        var culture = CultureInfo.GetCultureInfo(Language == "ar" ? "ar-EG" : "en-US");
        Thread.CurrentThread.CurrentCulture = culture;
        Thread.CurrentThread.CurrentUICulture = culture;
        CultureInfo.DefaultThreadCurrentCulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;

        foreach (Window window in System.Windows.Application.Current.Windows)
            window.FlowDirection = FlowDirection;

        LanguageChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ApplyTheme(string theme)
    {
        ClearInitialMergedDictionaries();
        Theme = theme == "Light" ? "Light" : "Dark";
        var uri = new Uri($"pack://application:,,,/Resources/Themes/{Theme}.xaml", UriKind.Absolute);
        var dict = new ResourceDictionary { Source = uri };
        var merged = System.Windows.Application.Current.Resources.MergedDictionaries;
        if (_theme is not null) merged.Remove(_theme);
        _theme = dict;
        merged.Add(dict);
        ThemeChanged?.Invoke(this, EventArgs.Empty);
    }

    public string Get(string key)
    {
        var value = System.Windows.Application.Current.TryFindResource(key);
        return value as string ?? key;
    }

    public string Format(string key, params object[] args) =>
        string.Format(CultureInfo.CurrentCulture, Get(key), args);
}
