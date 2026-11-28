using System.Globalization;
using LUMOS.UI;
using LUMOS.Core;

using LUMOS.Sdk;
namespace LUMOS.App.Battery;

/// <summary>
/// First-party LUMOS Battery application backed by real PM8941 SMBB/VADC/IADC hardware telemetry.
/// Can be pinned to the Start Screen at any size (displaying live full battery percentage) and
/// provides a clean, LUMOS-consistent overview of power state, live voltage/current/wattage,
/// thermal readings, estimated runtime, and quick Battery Saver controls.
/// </summary>
public sealed class LumosBatteryApp : IDisposable
{
    private const Int32 NominalCapacityMah = 3400; // Nokia Lumia 1520 (BV-4BW) 3400 mAh Li-ion

    private readonly ILumosAppContext _rt;
    private Int32 _scrollPx;
    private Int32 _contentHeight;
    private Int32 _lastViewH;
    private Int64 _lastHwPollMs;
    private volatile Boolean _dirty;

    // Live hardware telemetry read from /sys/class/power_supply & PM8941 VADC
    private String _health = "Good";
    private String _technology = "Li-ion";
    private String _chargeType = String.Empty;
    private String _powerSource = "Battery";
    private Int32 _usbVbusMv;
    private Double _pmicTempC;
    private Double _cpuTempC;

    public LumosBatteryApp(ILumosAppContext rt)
    {
        _rt = rt;
        RefreshHardwareDetails(force: true);
    }

    public Boolean NeedsPeriodicTick => true;

    public Boolean ConsumeDirty()
    {
        if (!_dirty) return false;
        _dirty = false;
        return true;
    }

    public void Tick()
    {
        RefreshHardwareDetails(force: false);
    }

    public void Scroll(Int32 delta)
    {
        Int32 viewH = _lastViewH > 0
            ? _lastViewH
            : Math.Max(_rt.Display.Canvas.Sc(140), _rt.Display.Canvas.Height - _rt.Display.NavBarHeight - LumuiChrome.AppBarHeight(_rt.Display.Canvas) - LumuiChrome.StatusBarHeight(_rt.Display.Canvas) - _rt.Display.Canvas.Sc(8));
        Int32 maxScroll = Math.Max(0, _contentHeight - viewH);
        _scrollPx = Math.Clamp(_scrollPx + delta, 0, maxScroll);
    }

    public Boolean HandleAction(LiteAction action, Int32 param, String? strParam)
    {
        _ = param;
        _ = strParam;
        switch (action)
        {
            case LiteAction.ToggleSaver:
                _rt.Battery.SetBatterySaverEnabled(!_rt.Battery.ReadSnapshot().BatterySaverEnabled, isAuto: false);
                return true;
            case LiteAction.BatteryOpenSettings:
                _rt.System.RequestLaunchApp("settings:battery");
                return true;
            case LiteAction.CompassRefresh:
                RefreshHardwareDetails(force: true);
                return true;
            default:
                return false;
        }
    }

    private void RefreshHardwareDetails(Boolean force)
    {
        Int64 now = Environment.TickCount64;
        if (!force && now - _lastHwPollMs < 2500)
        {
            return;
        }

        _lastHwPollMs = now;
        _rt.Sensors.RequestRefresh();
        HardwareSensorsSnapshot snap = _rt.Sensors.ReadSnapshot();
        _pmicTempC = snap.PmicTempCelsius;
        _cpuTempC = snap.CpuTempCelsius;

        String health = "Good";
        String tech = "Li-ion";
        String chargeType = String.Empty;
        String source = _rt.Battery.ReadSnapshot().IsCharging || _rt.Battery.ReadSnapshot().UsbPowerOnline ? "USB power" : "Battery";
        Int32 vbusMv = 0;

        try
        {
            if (Directory.Exists("/sys/class/power_supply"))
            {
                String[] dirs = Directory.GetDirectories("/sys/class/power_supply");
                for (Int32 i = 0; i < dirs.Length; i++)
                {
                    String uevPath = Path.Combine(dirs[i], "uevent");
                    if (!File.Exists(uevPath)) continue;
                    String[] lines = File.ReadAllLines(uevPath);
                    Boolean isUsb = false;
                    Boolean online = false;
                    Int32 localV = 0;
                    for (Int32 j = 0; j < lines.Length; j++)
                    {
                        String line = lines[j];
                        if (line.StartsWith("POWER_SUPPLY_HEALTH=", StringComparison.Ordinal))
                        {
                            String v = line["POWER_SUPPLY_HEALTH=".Length..].Trim();
                            if (!String.IsNullOrEmpty(v)) health = v;
                        }
                        else if (line.StartsWith("POWER_SUPPLY_TECHNOLOGY=", StringComparison.Ordinal))
                        {
                            String v = line["POWER_SUPPLY_TECHNOLOGY=".Length..].Trim();
                            if (!String.IsNullOrEmpty(v) && !v.Equals("Unknown", StringComparison.OrdinalIgnoreCase)) tech = v;
                        }
                        else if (line.StartsWith("POWER_SUPPLY_CHARGE_TYPE=", StringComparison.Ordinal))
                        {
                            String v = line["POWER_SUPPLY_CHARGE_TYPE=".Length..].Trim();
                            if (!String.IsNullOrEmpty(v) && !v.Equals("N/A", StringComparison.OrdinalIgnoreCase)) chargeType = v;
                        }
                        else if (line.StartsWith("POWER_SUPPLY_TYPE=", StringComparison.Ordinal))
                        {
                            String v = line["POWER_SUPPLY_TYPE=".Length..].Trim();
                            if (v.Contains("USB", StringComparison.OrdinalIgnoreCase) || v.Contains("Mains", StringComparison.OrdinalIgnoreCase))
                            {
                                isUsb = true;
                            }
                        }
                        else if (line.StartsWith("POWER_SUPPLY_ONLINE=1", StringComparison.Ordinal))
                        {
                            online = true;
                        }
                        else if (line.StartsWith("POWER_SUPPLY_VOLTAGE_NOW=", StringComparison.Ordinal))
                        {
                            if (Int32.TryParse(line["POWER_SUPPLY_VOLTAGE_NOW=".Length..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out Int32 uv) && uv > 100000)
                            {
                                localV = uv / 1000;
                            }
                        }
                    }

                    if (isUsb && online)
                    {
                        source = "USB power";
                        if (localV > 0) vbusMv = localV;
                    }
                }
            }

            // Read PM8941 VADC USB_IN (in_voltage0_input) if available
            String? vadcDir = _rt.Battery.ReadSnapshot().VadcSysfsDir;
            if (!String.IsNullOrEmpty(vadcDir))
            {
                String vbusPath = Path.Combine(vadcDir, "in_voltage0_input");
                if (File.Exists(vbusPath) &&
                    Double.TryParse(File.ReadAllText(vbusPath).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out Double rawVbus))
                {
                    Int32 mv = rawVbus > 20000.0 ? (Int32)(rawVbus / 1000.0) : (Int32)Math.Round(rawVbus);
                    if (mv is >= 3500 and <= 7000) vbusMv = mv;
                }
            }
        }
        catch { }

        _health = health;
        _technology = tech;
        _chargeType = chargeType;
        _powerSource = source;
        _usbVbusMv = vbusMv;
        _dirty = true;
    }

    public void Render(FramebufferCanvas fb, List<HitBox> hits, LiteTheme th, Int32 barH, Int32 navH)
    {
        fb.FillRect(0, 0, fb.Width, fb.Height, th.Bg);
        Int32 pad = LumuiChrome.PagePad(fb);
        Int32 fw = fb.Width - (pad * 2);

        Int32 appBarH = LumuiChrome.AppBarHeight(fb);
        Int32 topY = barH;
        Int32 clipBot = fb.Height - navH - appBarH - fb.Sc(8);

        fb.SetClip(0, topY, fb.Width, clipBot);
        Int32 startY = topY - _scrollPx;
        Int32 y = LumuiChrome.DrawPageHeader(fb, hits, th, startY, "POWER", "Battery", clipTopMinY: topY);

        Int32 pct = Math.Clamp(_rt.Battery.ReadSnapshot().Percent, 0, 100);
        Boolean charging = _rt.Battery.ReadSnapshot().IsCharging;
        Boolean saver = _rt.Battery.ReadSnapshot().BatterySaverEnabled;
        UInt32 levelCol = pct <= 15
            ? FramebufferCanvas.Hex(0xC93B3B)
            : (saver || pct <= 25 ? FramebufferCanvas.Hex(0xD97706) : FramebufferCanvas.Hex(0x1E7A4C));

        // 1. Hero Battery Level Card
        Int32 heroH = fb.Sc(148);
        if (y + heroH >= topY && y <= clipBot)
        {
            fb.FillRect(pad, y, fw, heroH, th.Surface);
            fb.FillRect(pad, y, fb.Sc(4), heroH, levelCol);

            // Large percentage figure on left
            String pctText = $"{pct}%";
            fb.DrawText(pad + fb.Sc(18), y + fb.Sc(64), pctText, fb.Sc(50), 2, th.Ink, fw - fb.Sc(128));

            // Crisp custom editorial battery cell graphic on right
            Int32 cellW = fb.Sc(86);
            Int32 cellH = fb.Sc(44);
            Int32 cellX = pad + fw - cellW - fb.Sc(22);
            Int32 cellY = y + fb.Sc(22);
            fb.StrokeRect(cellX, cellY, cellW, cellH, fb.Sc(2.0f), th.Ink2);
            fb.FillRect(cellX + cellW, cellY + fb.Sc(12), fb.Sc(6), cellH - fb.Sc(24), th.Ink2);
            Int32 innerPad = fb.Sc(5);
            Int32 innerMaxW = cellW - (innerPad * 2);
            Int32 fillW = Math.Max(fb.Sc(4), (innerMaxW * pct) / 100);
            fb.FillRect(cellX + innerPad, cellY + innerPad, fillW, cellH - (innerPad * 2), levelCol);
            if (charging)
            {
                fb.DrawGlyphCentered(cellX + (cellW / 2), cellY + (cellH / 2), LumuiDesignTokens.Glyphs.Bolt, fb.Sc(16), 3, FramebufferCanvas.Hex(0xFFFFFF));
            }

            // Status & estimated time
            String statusLine = charging
                ? (String.IsNullOrEmpty(_chargeType) ? LumuiLocale.T("Charging") : $"{LumuiLocale.T("Charging")} · {_chargeType}")
                : LumuiLocale.T(saver ? "Battery saver active" : "On battery");
            String estLine = BuildTimeEstimate(pct, charging, _rt.Battery.ReadSnapshot().CurrentMa);
            fb.DrawText(pad + fb.Sc(18), y + fb.Sc(92), statusLine, fb.Sc(15), 1, levelCol, fw - fb.Sc(36));
            fb.DrawText(pad + fb.Sc(18), y + fb.Sc(114), estLine, fb.Sc(12), 0, th.Ink2, fw - fb.Sc(36));

            // Full-width thin live charge progress bar at bottom of hero card
            Int32 barW = fw - fb.Sc(36);
            Int32 barY = y + heroH - fb.Sc(16);
            fb.FillRect(pad + fb.Sc(18), barY, barW, fb.Sc(6), th.Surface2);
            fb.FillRect(pad + fb.Sc(18), barY, Math.Max(fb.Sc(4), (barW * pct) / 100), fb.Sc(6), levelCol);
        }

        y += heroH + fb.Sc(16);

        // 2. Battery Saver Control Card
        if (y + fb.Sc(20) >= topY && y <= clipBot)
        {
            fb.DrawText(pad, y + fb.Sc(10), LumuiLocale.T("POWER SAVING"), fb.Sc(10), 1, th.InkAccent, fw);
        }

        y += fb.Sc(20);

        Int32 toggleH = fb.Sc(64);
        if (y + toggleH >= topY && y <= clipBot)
        {
            fb.FillRect(pad, y, fw, toggleH, th.Surface);
            fb.FillRect(pad, y, fb.Sc(4), toggleH, saver ? th.Accent : th.Hairline);
            fb.DrawText(pad + fb.Sc(16), y + fb.Sc(27), LumuiLocale.T("Battery saver"), fb.Sc(16), 1, th.Ink, fw - fb.Sc(96));
            String autoNote = _rt.Battery.ReadSnapshot().BatterySaverThresholdPercent > 0
                ? LumuiLocale.T($"Auto at {_rt.Battery.ReadSnapshot().BatterySaverThresholdPercent}%")
                : LumuiLocale.T("Dims screen and turns off key glow");
            fb.DrawText(pad + fb.Sc(16), y + fb.Sc(48), autoNote, fb.Sc(11.5f), 0, th.Ink2, fw - fb.Sc(96));

            // Clean LUMOS toggle switch on right
            Int32 swW = fb.Sc(50);
            Int32 swH = fb.Sc(26);
            Int32 swX = pad + fw - swW - fb.Sc(16);
            Int32 swY = y + ((toggleH - swH) / 2);
            fb.FillRect(swX, swY, swW, swH, saver ? th.Accent : th.Surface2);
            fb.StrokeRect(swX, swY, swW, swH, fb.Sc(1.2f), saver ? th.Accent : th.Hairline);
            Int32 knobW = fb.Sc(18);
            Int32 knobX = saver ? (swX + swW - knobW - fb.Sc(4)) : (swX + fb.Sc(4));
            fb.FillRect(knobX, swY + fb.Sc(4), knobW, swH - fb.Sc(8), FramebufferCanvas.Hex(0xFFFFFF));

            Int32 hitTop = Math.Max(y, topY);
            Int32 hitBot = Math.Min(y + toggleH, clipBot);
            if (hitBot > hitTop)
            {
                LiteUiPrimitives.AddHit(fb, hits, pad, hitTop, fw, hitBot - hitTop, LiteAction.ToggleSaver);
            }
        }

        y += toggleH + fb.Sc(8);

        // Link to Battery Saver automatic threshold in Settings
        Int32 linkH = fb.Sc(48);
        if (y + linkH >= topY && y <= clipBot)
        {
            fb.FillRect(pad, y, fw, linkH, th.Surface);
            fb.DrawGlyphCentered(pad + fb.Sc(20), y + (linkH / 2), LumuiDesignTokens.Glyphs.Sliders, fb.Sc(14), 3, th.Ink2);
            String threshTxt = _rt.Battery.ReadSnapshot().BatterySaverThresholdPercent > 0
                ? $"{LumuiLocale.T("Automatic threshold")} · {_rt.Battery.ReadSnapshot().BatterySaverThresholdPercent}%"
                : $"{LumuiLocale.T("Automatic threshold")} · {LumuiLocale.T("Never")}";
            fb.DrawText(pad + fb.Sc(42), y + fb.Sc(29), threshTxt, fb.Sc(14), 0, th.Ink, fw - fb.Sc(72));
            fb.DrawGlyphCentered(pad + fw - fb.Sc(16), y + (linkH / 2), 0xF054, fb.Sc(11), 3, th.Ink2);
            Int32 hitTop = Math.Max(y, topY);
            Int32 hitBot = Math.Min(y + linkH, clipBot);
            if (hitBot > hitTop)
            {
                LiteUiPrimitives.AddHit(fb, hits, pad, hitTop, fw, hitBot - hitTop, LiteAction.BatteryOpenSettings);
            }
        }

        y += linkH + fb.Sc(18);

        // 3. Battery Details Grid (2 columns)
        if (y + fb.Sc(20) >= topY && y <= clipBot)
        {
            fb.DrawText(pad, y + fb.Sc(10), LumuiLocale.T("DETAILS"), fb.Sc(10), 1, th.InkAccent, fw);
        }

        y += fb.Sc(20);

        Int32 mv = _rt.Battery.ReadSnapshot().Millivolts;
        Int32 ma = _rt.Battery.ReadSnapshot().CurrentMa;
        Double watts = (mv > 0 && ma != 0) ? (mv * Math.Abs(ma)) / 1_000_000.0 : 0.0;
        String voltVal = mv > 0 ? $"{mv / 1000.0:F2} V" : "—";
        String voltSub = LumuiLocale.T("Battery voltage");
        String currVal = ma != 0 ? $"{(charging ? "+" : "-")}{Math.Abs(ma)} mA" : "0 mA";
        String currSub = LumuiLocale.T(charging ? "Charge input" : "Active draw");
        String powVal = watts > 0.01 ? $"{watts:F2} W" : LumuiLocale.T("Standby");
        String powSub = LumuiLocale.T(charging ? "Charging rate" : "System load");
        String tempVal = _pmicTempC > 1.0 ? $"{_pmicTempC:F1} °C" : (_cpuTempC > 1.0 ? $"{_cpuTempC:F1} °C" : "—");
        String tempSub = LumuiLocale.T(_pmicTempC > 1.0 ? "Battery temperature" : "Device temperature");
        String healthVal = LumuiLocale.T(_health);
        String healthSub = $"{_technology} · {NominalCapacityMah} mAh";
        String srcVal = LumuiLocale.T(_powerSource);
        String srcSub = LumuiLocale.T(_usbVbusMv > 0 ? "USB charger" : "Internal battery");

        (String Label, String Value, String Sub, Int32 Glyph)[] metrics =
        [
            (LumuiLocale.T("VOLTAGE"),     voltVal,   voltSub,   LumuiDesignTokens.Glyphs.Bolt),
            (LumuiLocale.T("CURRENT"),     currVal,   currSub,   LumuiDesignTokens.Glyphs.ChartLine),
            (LumuiLocale.T("POWER"),       powVal,    powSub,    LumuiDesignTokens.Glyphs.BatteryFull),
            (LumuiLocale.T("TEMPERATURE"), tempVal,   tempSub,   LumuiDesignTokens.Glyphs.TemperatureHalf),
            (LumuiLocale.T("HEALTH"),      healthVal, healthSub, LumuiDesignTokens.Glyphs.Shield),
            (LumuiLocale.T("SOURCE"),      srcVal,    srcSub,    LumuiDesignTokens.Glyphs.Microchip)
        ];

        Int32 gap = fb.Sc(8);
        Int32 cols = fb.IsLandscape ? 3 : 2;
        Int32 cellCardW = (fw - (gap * (cols - 1))) / cols;
        Int32 cellCardH = fb.Sc(78);

        for (Int32 i = 0; i < metrics.Length; i++)
        {
            Int32 col = i % cols;
            Int32 row = i / cols;
            Int32 cx = pad + (col * (cellCardW + gap));
            Int32 cy = y + (row * (cellCardH + gap));
            if (cy + cellCardH >= topY && cy <= clipBot)
            {
                fb.FillRect(cx, cy, cellCardW, cellCardH, th.Surface);
                fb.StrokeRect(cx, cy, cellCardW, cellCardH, fb.Sc(1.0f), th.Hairline);
                fb.DrawGlyphCentered(cx + cellCardW - fb.Sc(18), cy + fb.Sc(18), metrics[i].Glyph, fb.Sc(12), 3, th.Ink2);
                fb.DrawText(cx + fb.Sc(12), cy + fb.Sc(20), metrics[i].Label, fb.Sc(9.5f), 1, th.InkAccent, cellCardW - fb.Sc(36));
                fb.DrawText(cx + fb.Sc(12), cy + fb.Sc(46), metrics[i].Value, fb.Sc(18), 2, th.Ink, cellCardW - fb.Sc(24));
                fb.DrawText(cx + fb.Sc(12), cy + fb.Sc(66), metrics[i].Sub, fb.Sc(10.5f), 0, th.Ink2, cellCardW - fb.Sc(24));
            }
        }

        Int32 gridRows = (metrics.Length + cols - 1) / cols;
        y += (gridRows * (cellCardH + gap)) + fb.Sc(12);
        _contentHeight = Math.Max(0, y - startY);
        _lastViewH = Math.Max(1, clipBot - topY);
        LumuiChrome.DrawScrollbar(fb, th, topY, clipBot, _contentHeight, _scrollPx);
        fb.ResetClip();

        ReadOnlySpan<LumuiAppBarItem> bar =
        [
            new LumuiAppBarItem(LumuiDesignTokens.Glyphs.Refresh, "Refresh", LiteAction.CompassRefresh),
            new LumuiAppBarItem(LumuiDesignTokens.Glyphs.Sliders, "Power settings", LiteAction.BatteryOpenSettings)
        ];
        LumuiChrome.DrawBottomAppBar(fb, hits, th, navH, bar);
    }

    private static String BuildTimeEstimate(Int32 pct, Boolean charging, Int32 currentMa)
    {
        if (charging)
        {
            if (pct >= 99) return "Fully charged";
            Int32 remainingMah = ((100 - pct) * NominalCapacityMah) / 100;
            Int32 chargeRateMa = Math.Max(350, Math.Abs(currentMa));
            Int32 mins = Math.Clamp((remainingMah * 60) / chargeRateMa, 5, 360);
            return mins >= 60 ? $"~{mins / 60}h {mins % 60}m until full" : $"~{mins}m until full";
        }

        if (pct <= 1) return "Connect charger soon";
        Int32 availMah = (pct * NominalCapacityMah) / 100;
        Int32 drawMa = Math.Abs(currentMa) is >= 80 and <= 2200 ? Math.Abs(currentMa) : 320;
        Int32 remMins = Math.Clamp((availMah * 60) / drawMa, 10, 48 * 60);
        return remMins >= 60 ? $"~{remMins / 60}h {remMins % 60}m estimated remaining" : $"~{remMins}m estimated remaining";
    }

    public void Dispose()
    {
    }
}
