---
title: "ADR-0095: Periphery is licensed AGPL-3.0-only, with a linking exception and a commercial license"
status: "Accepted"
status_note: ""
date: "2026-12-23"
authors: "@charles8051"
tags: ["decision", "licensing", "packaging"]
supersedes: ""
superseded_by: ""
---

# ADR-0095: Periphery is licensed AGPL-3.0-only, with a linking exception and a commercial license

## Status

Accepted 2026-12-23.

## Context

Periphery was released under PolyForm Small Business 1.0.0. That license is source-available. It charged larger companies
even for internal use, and nuget.org does not accept it as a license expression.

## Decisions

**D1. The license is AGPL-3.0-only.** Any company can use Periphery internally for free. Anyone who ships it in a product
offers the source of the combined work under the AGPL, or buys a commercial license.

**D2. A section 7 permission covers named components.** [LICENSE-EXCEPTION.md](../../LICENSE-EXCEPTION.md) lets an AGPL
user combine Periphery with components whose licenses conflict with the AGPL. RJCP.SerialPortStream, which
`Periphery.Serial.Rjcp` uses, is one. The others are inference runtimes an application may use beside Periphery. A new
dependency with a conflicting license needs an entry there first.

*Amended 2026-12-24:* the list also covers Avalonia, which `Periphery.Camera.Avalonia` and the desktop apps use. Avalonia
is MIT, but its calendar and autocomplete controls come from the Silverlight Toolkit under the Ms-PL. The FSF considers
the Ms-PL incompatible with the GPL family.

**D3. A commercial license stays available.** This needs one copyright holder, or a written grant from each contributor.
GPL, LGPL and AGPL code from other projects is still not accepted, although the AGPL alone would allow some of it.
Existing documents that forbid GPL code because of PolyForm keep that rule for this reason.

**D4. The Treehopper firmware is not under the AGPL.** It is compiled together with Silicon Labs code whose license
forbids sublicensing. Our part is MIT, like the Treehopper source it came from. The Keil startup file is removed, because
it gives no permission to redistribute it. The build reads it from the installed 8051 SDK.

## Consequences

- Packages already published keep the PolyForm license.
- The nuspec carries `AGPL-3.0-only`. The additional permission has no SPDX id, so it ships as a file in each package.
- Many companies do not allow AGPL dependencies. They need the commercial license.
