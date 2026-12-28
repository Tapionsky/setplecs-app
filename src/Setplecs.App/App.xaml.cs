using System.Globalization;
using System.Windows;
using System.Windows.Threading;
using Setplecs.App.Infrastructure;
using Setplecs.App.Views;

namespace Setplecs.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        L.Use(null);
        DispatcherUnhandledException += OnUnhandled;
        try
        {
            AppServices.Initialize();
            ApplyLanguage(AppServices.Current.Inventory.GetSetting(L.Setting));
        }
        catch (Exception ex)
        {
            MessageBox.Show(L.F($"Setplecs could not open its local data:\n\n{ex.Message}\n\nLocation: {AppPaths.DataDir}"),
                "Setplecs", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }
        AppServices.Current.Log.Write($"Setplecs {typeof(App).Assembly.GetName().Version} started · {Environment.OSVersion} · data {AppPaths.DataDir}");
        var w = new MainWindow();
        MainWindow = w;
        w.Show();
    }

    /// <summary>Loads the texts used from XAML before the first window is created.</summary>
    private void ApplyLanguage(string? saved)
    {
        L.Use(saved);
        CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.CurrentUICulture = L.Culture;
        if (L.Language != L.Spanish) return;
        var dictionaries = Resources.MergedDictionaries[0] is { MergedDictionaries.Count: > 0 } root ? root.MergedDictionaries : Resources.MergedDictionaries;
        var i = dictionaries.ToList().FindIndex(d => d.Source?.OriginalString.EndsWith("Strings.en.xaml", StringComparison.Ordinal) == true);
        dictionaries[i] = new ResourceDictionary { Source = new Uri("/Setplecs;component/Resources/Strings.es.xaml", UriKind.Relative) };
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        AppServices.Current?.Log.Write($"Unhandled exception: {e.Exception}");
        SetplecsDialog.Info(L.T("Unexpected error"), L.F($"{e.Exception.Message}\n\nThe technical details were saved in {AppPaths.Logs}."));
        e.Handled = true;
    }
}
