using System;
using System.IO;
using System.Runtime.InteropServices;

namespace SuzuEmojy.Windows.WeChat;

internal static class WxgfOpacity
{
    internal static bool Available => File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "suzu-jbig.dll"));
    internal static byte[] Decode(byte[] bytes, int width, int height)
    {
        var alpha = new byte[checked(width * height)];
        if (bytes.Length == 0) { for (int i = 0; i < alpha.Length; i++) alpha[i] = 255; return alpha; }
        if (bytes.Length < 20 || bytes[0] != 0 || bytes[1] != 0 || bytes[2] != 1 || bytes[3] != 0)
            throw new InvalidDataException("微信 WXGF 透明蒙版不完整或不是单平面 JBIG");
        int encodedWidth = Number(bytes, 4), encodedHeight = Number(bytes, 8);
        if (encodedWidth < width || encodedWidth > width + (width & 1) ||
            encodedHeight < height || encodedHeight > height + (height & 1))
            throw new InvalidDataException("微信 WXGF 透明蒙版尺寸不一致");
        var full = new byte[checked(encodedWidth * encodedHeight)];
        if (!Available) throw new IOException("缺少内置微信透明蒙版解码器 suzu-jbig.dll");
        if (suzu_jbig_decode(bytes, bytes.Length, full, encodedWidth, encodedHeight) != 0)
            throw new InvalidDataException("微信 WXGF 透明蒙版解码失败");
        for (int y = 0; y < height; y++) Buffer.BlockCopy(full, y * encodedWidth, alpha, y * width, width);
        return alpha;
    }
    private static int Number(byte[] bytes, int p) => unchecked((bytes[p] << 24) | (bytes[p + 1] << 16) | (bytes[p + 2] << 8) | bytes[p + 3]);
    [DllImport("suzu-jbig.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int suzu_jbig_decode(byte[] input, int length, [Out] byte[] alpha, int width, int height);
}
