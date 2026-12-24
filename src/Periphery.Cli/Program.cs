// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using Periphery.Cli;
using Spectre.Console.Cli;

var app = new CommandApp();
app.Configure(CliApp.Configure);

return await app.RunAsync(args);
