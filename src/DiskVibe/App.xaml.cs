using System.Windows;

namespace DiskVibe;

public partial class App : Application
{
    public bool IsLightTheme { get; private set; }

    public void SetTheme(bool light)
    {
        if (light == IsLightTheme) return;
        var theme = new ResourceDictionary
        {
            Source = new Uri($"/DiskVibe;component/Themes/{(light ? "Light" : "Dark")}.xaml", UriKind.Relative)
        };
        Resources.MergedDictionaries[0] = theme;
        IsLightTheme = light;
        foreach (Window window in Windows) NativeWindow.ApplyTheme(window, light);
    }
}
