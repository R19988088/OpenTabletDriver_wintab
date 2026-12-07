using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenTabletDriver.Slim
{
    /// <summary>
    /// 手感参数，和 wintab-shim 共用的同一个文件：
    /// %LOCALAPPDATA%\OTDWintab\feel.json
    ///
    /// 注意：**不能用反射式 JsonSerializer**。裁剪发布（PublishTrimmed）会把反射元数据裁掉，
    /// 反序列化不报错但会悄悄退回默认值 —— 表现为界面里所有数字都是 0/60/2/100%。
    /// 这里走源生成上下文，裁剪后也能正常读写。
    /// </summary>
    public sealed class FeelConfig
    {
        public double DeadZone { get; set; }
        public double Elasticity { get; set; } = 6.0;
        public int StrokeFilter { get; set; } = 2;
        public double MaxPressure { get; set; } = 1.0;
        public string InputMode { get; set; } = "winTab";

        /// <summary>
        /// 点距（毫米）。0 = 关闭，保持 Wacom 原版的时间采样出点（每 5 ms 一个包）；
        /// 大于 0 时 wintab-shim 在相邻两包之间按等弧长补点，出点间距不再随速度变化。
        /// 保留这个字段是为了让本程序写回 feel.json 时不把用户手填的 Spacing 抹掉。
        /// </summary>
        public double Spacing { get; set; }

        // 「输入」页底部那三个触摸开关。只由本程序写，wintab-shim 不读它们，
        // 开关状态直接决定 TouchEngine 要不要把对应手势翻译成按键。
        public bool TouchUndo { get; set; } = true;
        public bool TouchRotate { get; set; } = true;
        public bool TouchZoom { get; set; } = true;

        /// <summary>
        /// 双指缩放方向反转：默认两指张开=放大；有些程序把 Ctrl+Plus 当缩小，
        /// 或用户习惯相反，就在「输入」页打开这个开关。
        /// </summary>
        public bool TouchZoomInvert { get; set; }

        /// <summary>
        /// 单指触摸移动方式：true = 像鼠标/触控板一样相对移动，false = 点对点绝对映射。
        /// 默认相对：绝对映射在手指走到触摸区边缘时会一直停在屏幕右/下边缘，
        /// 相对模式可以把手指抬起来重新从中间开始，不会卡边。
        /// </summary>
        public bool TouchMouseMode { get; set; } = true;

        private static string FilePath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OTDWintab",
            "feel.json");

        public static FeelConfig Load()
        {
            try
            {
                var path = FilePath;
                if (File.Exists(path))
                {
                    var cfg = JsonSerializer.Deserialize(File.ReadAllText(path), FeelJson.Default.FeelConfig);
                    if (cfg != null)
                        return cfg;
                }
            }
            catch
            {
                // 配置损坏就按默认值来
            }

            return new FeelConfig();
        }

        public void Save()
        {
            try
            {
                var path = FilePath;
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                File.WriteAllText(
                    path,
                    JsonSerializer.Serialize(this, FeelJson.Default.FeelConfig));
            }
            catch
            {
                // 写盘失败不该影响界面操作
            }
        }
    }

    [JsonSourceGenerationOptions(WriteIndented = true)]
    [JsonSerializable(typeof(FeelConfig))]
    internal partial class FeelJson : JsonSerializerContext
    {
    }
}
