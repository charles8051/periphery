// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using Avalonia;

namespace Periphery.Camera.Avalonia.Tests;

public sealed class PreviewLayoutTests
{
    [Theory]
    [InlineData(0, 720, 800, 600)]
    [InlineData(1280, 0, 800, 600)]
    [InlineData(-1280, 720, 800, 600)]
    [InlineData(1280, -720, 800, 600)]
    [InlineData(1280, 720, 0, 0)]
    [InlineData(1280, 720, 0, 600)]
    [InlineData(1280, 720, 800, 0)]
    [InlineData(1280, 720, -800, 600)]
    [InlineData(1280, 720, 800, -600)]
    [InlineData(double.NaN, 720, 800, 600)]
    [InlineData(1280, 720, double.NaN, 600)]
    [InlineData(double.PositiveInfinity, 720, 800, 600)]
    [InlineData(1280, 720, 800, double.PositiveInfinity)]
    public void ComputeUniformDestination_InvalidBounds_ReturnsEmptyRectWithoutNaN(
        double srcW, double srcH, double dstW, double dstH)
    {
        var rect = PreviewLayout.ComputeUniformDestination(new Size(srcW, srcH), new Size(dstW, dstH));

        Assert.Equal(default, rect);
        Assert.False(double.IsNaN(rect.X));
        Assert.False(double.IsNaN(rect.Y));
        Assert.False(double.IsNaN(rect.Width));
        Assert.False(double.IsNaN(rect.Height));
    }

    [Fact]
    public void ComputeUniformDestination_LandscapeIntoSquare_LetterboxesVertically()
    {
        var rect = PreviewLayout.ComputeUniformDestination(new Size(1600, 800), new Size(400, 400));

        Assert.Equal(0, rect.X, precision: 6);
        Assert.Equal(100, rect.Y, precision: 6);
        Assert.Equal(400, rect.Width, precision: 6);
        Assert.Equal(200, rect.Height, precision: 6);
    }

    [Fact]
    public void ComputeUniformDestination_PortraitIntoSquare_PillarboxesHorizontally()
    {
        var rect = PreviewLayout.ComputeUniformDestination(new Size(800, 1600), new Size(400, 400));

        Assert.Equal(100, rect.X, precision: 6);
        Assert.Equal(0, rect.Y, precision: 6);
        Assert.Equal(200, rect.Width, precision: 6);
        Assert.Equal(400, rect.Height, precision: 6);
    }

    [Fact]
    public void ComputeUniformDestination_SquareIntoWide_PillarboxesHorizontally()
    {
        var rect = PreviewLayout.ComputeUniformDestination(new Size(500, 500), new Size(1000, 400));

        Assert.Equal(300, rect.X, precision: 6);
        Assert.Equal(0, rect.Y, precision: 6);
        Assert.Equal(400, rect.Width, precision: 6);
        Assert.Equal(400, rect.Height, precision: 6);
    }

    [Fact]
    public void ComputeUniformDestination_MatchingAspect_FillsTargetExactly()
    {
        var rect = PreviewLayout.ComputeUniformDestination(new Size(1280, 720), new Size(640, 360));

        Assert.Equal(0, rect.X, precision: 6);
        Assert.Equal(0, rect.Y, precision: 6);
        Assert.Equal(640, rect.Width, precision: 6);
        Assert.Equal(360, rect.Height, precision: 6);
    }
}
