using System.Reflection;

namespace Petryk.Infrastructure;

/// <summary>Version of this build, with the commit when the build knew it: "1.0.0+4f2a...".</summary>
public static class AppInfo
{
    public static string Version { get; } =
        typeof(AppInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "?";
}
