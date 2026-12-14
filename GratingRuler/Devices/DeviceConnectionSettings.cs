using System.IO;
using System.Net;
using System.Text.Json;

namespace GratingRuler.Devices;

public sealed record DeviceConnectionSettings
{
    public required bool IsSimulation { get; init; }
    public required string Address { get; init; }
    public required int Port { get; init; }
    public int MonitorIntervalMs { get; init; } = 200;
    public SafetyInputSettings[] SafetyInputs { get; init; } = [];

    public static DeviceConnectionSettings Load()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "device-settings.json");
        var settings = JsonSerializer.Deserialize<DeviceConnectionSettings>(File.ReadAllText(path))
            ?? throw new InvalidOperationException("device-settings.json 内容为空。");
        settings.Validate();
        return settings;
    }

    public void Validate()
    {
        if (MonitorIntervalMs is < 50 or > 1000)
            throw new InvalidOperationException("监控周期必须在 50–1000 ms 之间。");
        if (SafetyInputs is null || SafetyInputs.Any(input => input is null || input.Port < 0 || input.Bit < 0
            || input.Signal is not ("SafetyCircuit" or "Door" or "LightCurtain"))
            || SafetyInputs.Select(input => input.Signal).Distinct().Count() != SafetyInputs.Length)
            throw new InvalidOperationException("安全输入配置无效，每种信号只能配置一次。");
        if (Address is null) throw new InvalidOperationException("device-settings.json 缺少 Address。");
        if (IsSimulation) return;
        if (!IPAddress.TryParse(Address, out _))
            throw new InvalidOperationException("请在 device-settings.json 中配置有效的 ACS IP 地址。");
        if (Port is < 1 or > 65535)
            throw new InvalidOperationException("请在 device-settings.json 中配置实际 TCP 端口（1–65535）。");
    }
}

// 实际端口、位号及正常电平必须来自电气配置，缺失信号不会被假定为正常。
public sealed record SafetyInputSettings(
    [property: System.Text.Json.Serialization.JsonRequired] string Signal,
    [property: System.Text.Json.Serialization.JsonRequired] int Port,
    [property: System.Text.Json.Serialization.JsonRequired] int Bit,
    [property: System.Text.Json.Serialization.JsonRequired] bool HealthyLevel);
