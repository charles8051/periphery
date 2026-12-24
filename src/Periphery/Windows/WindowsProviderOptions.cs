// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System.Runtime.Versioning;

namespace Periphery.Windows;

/// <summary>
/// Configuration options for the Windows device provider.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed record WindowsProviderOptions
{
}
