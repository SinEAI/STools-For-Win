using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using STools.Features.Brightness;
using STools.Features.Touchpad;
using Xunit;

namespace STools.Rebuild.Tests;

public sealed class AotBackendBrightnessTests
{
    [Fact]
    public void NativeWmiEnumeratesBrightnessMethodClassAndBuildsTypedInputWithoutWritingHardware()
    {
        using var apartment = new BrightnessWmi.Apartment();
        using var services = BrightnessWmi.Connect();
        using var rows = BrightnessWmi.Query(services,
            "SELECT * FROM meta_class WHERE __CLASS = 'WmiMonitorBrightnessMethods'");
        using var row = BrightnessWmi.Next(rows);
        Assert.NotEqual(0, row.Pointer);
        using var className = BrightnessWmi.ReadProperty(row, "__CLASS");
        Assert.Equal("WmiMonitorBrightnessMethods", className.As<string>());
        using var end = BrightnessWmi.Next(rows);
        Assert.Equal(0, end.Pointer);

        using var input = BrightnessWmi.CreateSetParameters(services, 36);
        using var timeout = BrightnessWmi.ReadProperty(input, "Timeout");
        using var level = BrightnessWmi.ReadProperty(input, "Brightness");
        Assert.Equal(1, timeout.As<int>());
        Assert.Equal((byte)36, level.As<byte>());
    }

    [Fact]
    public void ActiveBrightnessQueryReadsValidLevelsOrReportsAbsentProvider()
    {
        try
        {
            foreach (var (name, level) in BrightnessWmi.ReadActive())
            {
                Assert.False(string.IsNullOrEmpty(name));
                Assert.InRange(level, 0, 100);
            }
        }
        catch (COMException ex) when (BrightnessWmi.ProviderUnavailable(ex.HResult))
        {
            // Windows reports WBEM_E_NOT_SUPPORTED on desktops without an internal panel.
        }
    }

    [Fact]
    public void BrightnessAndTouchpadReadLegacySettingsAndPreserveTheSerializedFormat()
    {
        var options = new JsonSerializerOptions
        {
            WriteIndented = true, IncludeFields = true, Converters = { new JsonStringEnumConverter() }
        };

        var brightness = new BrightnessSettings { LastBrightness = new() { ["test-display"] = 37 }, StepPercent = 15 };
        var oldBrightness = JsonSerializer.Serialize(brightness, options);
        var parsedBrightness = JsonSerializer.Deserialize(oldBrightness, BrightnessJsonContext.Default.BrightnessSettings)!;
        Assert.Equal(37, parsedBrightness.LastBrightness["test-display"]);
        Assert.Equal(oldBrightness, JsonSerializer.Serialize(parsedBrightness, BrightnessJsonContext.Default.BrightnessSettings));

        var touchpad = new ThreeFingerDragSettings { Fingers = 4, StartThresholdMm = 1.5, LiftGraceMs = 75 };
        var oldTouchpad = JsonSerializer.Serialize(touchpad, options);
        var parsedTouchpad = JsonSerializer.Deserialize(oldTouchpad, TouchpadJsonContext.Default.ThreeFingerDragSettings)!;
        Assert.Equal(1.5, parsedTouchpad.StartThresholdMm);
        Assert.Equal(oldTouchpad, JsonSerializer.Serialize(parsedTouchpad, TouchpadJsonContext.Default.ThreeFingerDragSettings));
    }
}
