// Stub from the taskbar-host branch so that TaskbarHost.Present compiles on its own.
// DELETE THIS FILE when merging with the renderer branch, which owns ClaudePetryk.Rendering.WidgetFrame.
namespace ClaudePetryk.Rendering;

/// <summary>One widget image: premultiplied BGRA (Pbgra32), top-down rows, stride Width * 4.</summary>
public sealed record WidgetFrame(int Width, int Height, byte[] Pixels);
