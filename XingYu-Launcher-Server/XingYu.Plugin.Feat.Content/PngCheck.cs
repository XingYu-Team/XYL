// PngCheck.cs —— 皮肤 PNG 体检（magic + IHDR 尺寸 64x64/64x32 + ≤256KB）。
// 默认皮肤池不属于任何玩家账号，走不了平台 SkinStore.Set 的校验，所以在插件内本地做同样三项检查；
// 应用到玩家时仍会再由 ISkinStore.Set 校验一次（双保险）。
using System;

namespace XingYu.Plugins.Feat.Content;

/// <summary>PNG 皮肤文件校验：与旧 SkinStore.ValidatePng 逐条一致，错误文案保持原文。</summary>
internal static class PngCheck
{
    /// <summary>单张皮肤上限 256KB（与 ISkinStore.Set 的上限保持一致）。</summary>
    internal const int MaxSkinBytes = 256 * 1024;

    /// <summary>校验 PNG：magic + IHDR 尺寸必须 64x64 或 64x32 + 体积上限。</summary>
    internal static (bool Ok, string Error) Validate(byte[] data)
    {
        if (data is null || data.Length == 0) return (false, "皮肤数据为空");
        if (data.Length > MaxSkinBytes) return (false, $"皮肤文件过大（{data.Length} 字节，上限 {MaxSkinBytes}）");
        if (data.Length < 24) return (false, "不是有效的 PNG（文件过短）");

        ReadOnlySpan<byte> magic = stackalloc byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        for (var i = 0; i < magic.Length; i++)
        {
            if (data[i] != magic[i]) return (false, "不是有效的 PNG（magic 不匹配）");
        }

        // IHDR: 8 字节 magic + 4 字节长度 + 4 字节 "IHDR" + 4 宽 + 4 高
        if (data[12] != (byte)'I' || data[13] != (byte)'H' || data[14] != (byte)'D' || data[15] != (byte)'R')
            return (false, "PNG 缺少 IHDR 块");

        var width = (data[16] << 24) | (data[17] << 16) | (data[18] << 8) | data[19];
        var height = (data[20] << 24) | (data[21] << 16) | (data[22] << 8) | data[23];
        var sizeOk = width == 64 && (height == 64 || height == 32);
        if (!sizeOk) return (false, $"皮肤尺寸必须是 64x64 或 64x32，当前 {width}x{height}");
        return (true, "");
    }
}
