// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using Avalonia;

namespace Periphery.Camera.Avalonia;

/// <summary>
/// Pure aspect-fit geometry helpers for <see cref="CameraPreview"/>.
/// </summary>
internal static class PreviewLayout
{
    /// <summary>
    /// Computes the centered, uniform-aspect destination rectangle for fitting
    /// <paramref name="source"/> inside <paramref name="target"/>.
    /// </summary>
    /// <remarks>
    /// Returns <see langword="default"/> (an empty <see cref="Rect"/> at the
    /// origin with zero width and height) when either <paramref name="source"/>
    /// or <paramref name="target"/> has non-positive or non-finite dimensions,
    /// avoiding <c>0 / 0 = NaN</c> before the first layout pass.
    /// </remarks>
    public static Rect ComputeUniformDestination(Size source, Size target)
    {
        if (source.Width <= 0 || source.Height <= 0
            || target.Width <= 0 || target.Height <= 0
            || !double.IsFinite(source.Width) || !double.IsFinite(source.Height)
            || !double.IsFinite(target.Width) || !double.IsFinite(target.Height))
        {
            return default;
        }

        var srcAspect = source.Width / source.Height;
        var dstAspect = target.Width / target.Height;
        double width, height;
        if (srcAspect > dstAspect)
        {
            width = target.Width;
            height = target.Width / srcAspect;
        }
        else
        {
            height = target.Height;
            width = target.Height * srcAspect;
        }

        var x = (target.Width - width) / 2;
        var y = (target.Height - height) / 2;
        return new Rect(x, y, width, height);
    }
}
