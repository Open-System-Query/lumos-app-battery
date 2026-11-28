# LUMOS-App-Battery

Battery telemetry and power-saving application for [LUMOS](https://github.com/Open-System-Query/LUMOS).

[![License: GPL-3.0-only](https://img.shields.io/badge/License-GPL--3.0--only-blue.svg)](LICENSE)

<p>
  <img src="docs/media/preview.png" alt="LUMOS Battery" width="280" />
</p>

---

## Features

- Displays live charge percentage, charging status, estimated runtime, and health state.
- Reads hardware power telemetry (voltage, current, wattage, temperature) through the LUMOS battery and sensor services.
- Provides a direct Battery Saver toggle and updates the Battery live tile on Start.

## Manifest

| Field | Value |
| --- | --- |
| **App ID** | `battery` |
| **Category** | System |
| **Permissions** | None |
| **SDK Services** | `Battery`, `Display`, `Sensors`, `System` |

## Building

Built independently against `LUMOS.Sdk` and packaged as a `.lumos` app:

```sh
# Standalone check
dotnet build Source/LUMOS.App.Battery/LUMOS.App.Battery.csproj -c Release

# Package and install over USB
ldb pack . ./battery.lumos
ldb install ./battery.lumos
```

## License

GPL-3.0-only. See [LICENSE](LICENSE).
