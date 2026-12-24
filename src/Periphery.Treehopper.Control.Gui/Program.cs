// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System;
using Avalonia;

namespace Periphery.Treehopper.Control.Gui;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args) =>
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();
}
