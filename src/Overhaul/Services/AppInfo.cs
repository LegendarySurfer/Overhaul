using System.Reflection;

namespace Overhaul.Services;

public static class AppInfo
{
    /// <summary>Versión de Overhaul: la de &lt;Version&gt; en Overhaul.csproj.</summary>
    public static string Version { get; } =
        (typeof(AppInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0")
        .Split('+')[0]; // El SDK añade "+<commit>" al final.
}
