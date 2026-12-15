using System;

namespace SonicRoute.Core.Compat
{
    /// <summary>
    /// Math.Clamp 的最小兼容垫片。
    ///
    /// 原因：Math.Clamp 是 .NET Standard 2.1 / .NET Core 2.0+ 引入的 API，
    /// .NET Framework 4.8 的 mscorlib 不含该方法（已核对 net471 参考程序集）。
    ///
    /// 语义与 System.Math.Clamp 完全一致，包括边界行为：
    ///   - value &lt; min → 返回 min；value &gt; max → 返回 max；否则返回 value
    ///   - min &gt; max 时返回 min（与 BCL 行为一致）
    ///   - double.NaN 参与比较恒为 false，最终返回 NaN（与 BCL 行为一致）
    ///
    /// Core 和引用它的兼容测试使用同一实现。
    /// </summary>
    public static class MathEx
    {
        public static int Clamp(int value, int min, int max) =>
            value < min ? min : (value > max ? max : value);

        public static float Clamp(float value, float min, float max) =>
            value < min ? min : (value > max ? max : value);

        public static double Clamp(double value, double min, double max) =>
            value < min ? min : (value > max ? max : value);
    }
}
