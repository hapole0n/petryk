namespace ClaudePetryk.Rendering;

public enum WidgetTheme { Dark, Light }

/// <summary>Full: label, bar, percent left and reset time per row. Compact: label and percent only.</summary>
public enum WidgetMode { Full, Compact }

/// <summary>
/// One widget image in physical pixels: premultiplied BGRA (Pbgra32), top-down rows, stride Width * 4. Every pixel has
/// alpha >= 1, so the whole rectangle takes mouse input. Frames from <see cref="WidgetRenderer.ComposeFrame"/> reuse a ring
/// of three buffers: copy the pixels before the third following ComposeFrame call.
/// </summary>
public sealed class WidgetFrame(int width, int height, byte[] pixels)
{
    public int Width { get; } = width;
    public int Height { get; } = height;
    public byte[] Pixels { get; } = pixels;
}
