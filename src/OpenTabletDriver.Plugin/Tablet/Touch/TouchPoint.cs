using System.Numerics;

namespace OpenTabletDriver.Plugin.Tablet.Touch
{
    public class TouchPoint
    {
        public byte TouchID;
        public Vector2 Position;

        // Wacom 0x21 每个触点 8 字节：ID、状态、X、Y、以及最后 2 字节的接触面积/压力。
        // 手掌的这 2 字节明显大于手指（现场 PTH-660：手掌 0x1215–0x1417，手指 0x0202–0x0402），
        // 用它做手掌剔除；不设置（0）的解析器保持原样。
        public ushort Size;

        public override string ToString()
        {
            return $"Point #{TouchID}: {Position} size={Size};";
        }
    }
}
