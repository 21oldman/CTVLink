using System.IO;
using System.Text.Json;

namespace CTVLink.Host.Models;

/// <summary>Host 端持久化设置。落在 %AppData%\CTVLink\host_settings.json。</summary>
public sealed class HostSettings
{
    /// <summary>auto | 4k | 1440p | 1080p</summary>
    /* 默认按电视能力（auto）：起点取电视上报的最大分辨率，
     * 之后由自适应根据网络情况往下压（见 BitratePolicy.Ladder）。 */
    public string Resolution { get; set; } = "auto";
    public int Fps { get; set; } = 60;
    public int BitrateKbps { get; set; } = 18000;
    /// <summary>空 = 自动选择编码器。</summary>
    public string EncoderName { get; set; } = "";

    /// <summary>
    /// 画面适配方式：
    ///   fit     = 保持电脑原有比例完整显示，多余区域留黑边（不丢内容，但有黑边）；
    ///   fill    = 居中裁剪填满电视，保持比例但边缘内容会被切掉；
    ///   stretch = 平铺拉伸，源完整铺满电视，内容不丢但比例会变形。
    /// </summary>
    public string AspectMode { get; set; } = "fit";
    public bool AudioEnabled { get; set; } = true;
    /// <summary>用户可调音画偏移，-200~+200ms。</summary>
    public int AudioOffsetMs { get; set; }
    public bool AudioPrivacyAccepted { get; set; }
    /// <summary>v1 仅保留配置项，不做实际加密。</summary>
    public bool EncryptionEnabled { get; set; }

    /// <summary>编码质量：0=速度优先 1=平衡 2=质量优先（影响同码率下的清晰度）</summary>
    public int EncodeQuality { get; set; } = 2;

    /// <summary>采集后端：auto | wgc | dxgi | gdi</summary>
    public string CaptureBackend { get; set; } = "auto";

    /// <summary>投屏内容：screen | window</summary>
    public string CaptureTarget { get; set; } = "screen";

    /// <summary>记住上次选择的窗口（按标题匹配，句柄每次启动都会变）</summary>
    public string WindowTitle { get; set; } = "";
    /// <summary>tv_id → session_token，免重复配对。</summary>
    public Dictionary<string, string> Tokens { get; set; } = new(StringComparer.Ordinal);

    public static string Dir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CTVLink");

    public static string FilePath => Path.Combine(Dir, "host_settings.json");

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static HostSettings Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new HostSettings();
            var json = File.ReadAllText(FilePath);
            var s = JsonSerializer.Deserialize<HostSettings>(json, Options) ?? new HostSettings();
            s.Tokens ??= new Dictionary<string, string>(StringComparer.Ordinal);
            return s;
        }
        catch (Exception)
        {
            return new HostSettings();
        }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Options));
        }
        catch (Exception)
        {
            // 设置写不进去不应影响投屏
        }
    }
}
