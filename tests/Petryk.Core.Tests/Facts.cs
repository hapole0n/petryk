using Petryk.Infrastructure;
using Petryk.Speech;

namespace Petryk.Tests;

/// <summary>A test of something that only Windows has. Elsewhere it is reported as skipped, not as passed.</summary>
public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute() => Skip = OperatingSystem.IsWindows() ? null : "Windows only";
}

/// <summary>A test with the real speech models of tools/get-models.sh. Without them it is reported as skipped.</summary>
public sealed class ModelsFactAttribute : FactAttribute
{
    public static readonly AppSettings Settings = new() { VoskModel = SpeechModelPaths.NoVosk };

    public ModelsFactAttribute() => Skip = SpeechModelPaths.Locate(Settings, out var problem) is null ? problem + ", run tools/get-models.sh" : null;
}
