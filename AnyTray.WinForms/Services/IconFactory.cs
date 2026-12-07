using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

namespace AnyTray.Services
{
    /// <summary>
    /// 图标加载：统一以 png 为源资产。
    ///
    /// Windows 的快捷方式 / exe / 托盘只认图标资源（.ico 或 PE 里的 RT_GROUP_ICON），
    /// 裸 png 会显示成空白，所以配置里指向 png 时这里现场把 png 转成 ICO 再用：
    ///   1) 生成的 ICO 写一份到 png 旁边（同名 .ico），方便用户拿去做快捷方式；
    ///   2) 目录不可写就只用内存里的 ICO，不影响托盘显示。
    ///
    /// ICO 内所有帧都用 32bpp DIB（不用 PNG 压缩帧），System.Drawing.Icon 与
    /// Explorer 都能安全读取。
    /// </summary>
    public static class IconFactory
    {
        /// <summary>生成帧的尺寸档位（含 125% / 150% DPI 的 20 / 40）。</summary>
        private static readonly int[] Sizes = { 16, 20, 24, 32, 40, 48, 64, 128, 256 };

        /// <summary>加载 png / ico；调用方负责兜底（系统图标）。</summary>
        public static Icon Load(string path)
        {
            string ext = (Path.GetExtension(path) ?? "").ToLowerInvariant();
            if (ext == ".ico")
                return new Icon(path);
            if (ext != ".png")
                throw new NotSupportedException("图标只支持 .png / .ico：" + path);

            byte[] ico = BuildIco(File.ReadAllBytes(path));
            string cache = CacheIco(ico, path);
            if (cache != null)
            {
                try { return new Icon(cache); }
                catch (Exception ex) { LogService.Debug("读取 ico 缓存失败，改用内存图标：" + ex.Message); }
            }
            return new Icon(new MemoryStream(ico));
        }

        /// <summary>把 png 转成 ICO 字节（多尺寸 32bpp DIB 帧）。</summary>
        public static byte[] BuildIco(byte[] pngBytes)
        {
            using (var src = new MemoryStream(pngBytes))
            using (var image = Image.FromStream(src))
            {
                int maxDim = Math.Max(image.Width, image.Height);
                var frames = new List<KeyValuePair<int, byte[]>>();
                foreach (int size in Sizes)
                {
                    if (size > maxDim) continue; // 不放大，缺的档位交给系统缩放
                    frames.Add(new KeyValuePair<int, byte[]>(size, BuildFrame(image, size)));
                }
                if (frames.Count == 0)
                    frames.Add(new KeyValuePair<int, byte[]>(Math.Min(maxDim, 256), BuildFrame(image, Math.Min(maxDim, 256))));

                int count = frames.Count;
                int offset = 6 + 16 * count;
                using (var ms = new MemoryStream())
                using (var bw = new BinaryWriter(ms))
                {
                    bw.Write((ushort)0);      // reserved
                    bw.Write((ushort)1);      // type = icon
                    bw.Write((ushort)count);

                    foreach (var kv in frames)
                    {
                        int size = kv.Key;
                        byte b = (byte)(size >= 256 ? 0 : size); // 256 记作 0
                        bw.Write(b);              // width
                        bw.Write(b);              // height
                        bw.Write((byte)0);        // palette
                        bw.Write((byte)0);        // reserved
                        bw.Write((ushort)1);      // planes
                        bw.Write((ushort)32);     // bpp
                        bw.Write(kv.Value.Length);
                        bw.Write(offset);
                        offset += kv.Value.Length;
                    }
                    foreach (var kv in frames) bw.Write(kv.Value);
                    bw.Flush();
                    return ms.ToArray();
                }
            }
        }

        /// <summary>把 ICO 写到 png 旁的 .ico；成功返回路径，失败返回 null（不抛）。</summary>
        private static string CacheIco(byte[] ico, string pngPath)
        {
            try
            {
                string target = Path.ChangeExtension(pngPath, ".ico");
                if (File.Exists(target) && File.GetLastWriteTimeUtc(target) >= File.GetLastWriteTimeUtc(pngPath))
                    return target;

                File.WriteAllBytes(target, ico);
                LogService.Info("已由 png 生成 ico（可直接用于快捷方式）：" + target);
                return target;
            }
            catch (Exception ex)
            {
                // 只读目录（Program Files 等）属正常情况，内存里用即可
                LogService.Debug("ico 缓存写入失败，改用内存图标：" + ex.Message);
                return null;
            }
        }

        /// <summary>单帧 32bpp DIB：INFOHEADER + 自下而上 BGRA + 1bpp AND 掩码。</summary>
        private static byte[] BuildFrame(Image src, int size)
        {
            using (var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.CompositingMode = CompositingMode.SourceCopy;
                    g.CompositingQuality = CompositingQuality.HighQuality;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.SmoothingMode = SmoothingMode.HighQuality;
                    g.Clear(Color.Transparent);
                    g.DrawImage(src, new Rectangle(0, 0, size, size));
                }

                int maskStride = ((size + 31) / 32) * 4;
                var xor = new byte[size * size * 4];
                var mask = new byte[maskStride * size];
                BitmapData data = bmp.LockBits(new Rectangle(0, 0, size, size),
                    ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                try
                {
                    int stride = Math.Abs(data.Stride);
                    var row = new byte[stride];
                    for (int y = 0; y < size; y++)
                    {
                        // DIB 自下而上：源位图第 y 行写到倒数第 y 行
                        IntPtr p = IntPtr.Add(data.Scan0, (size - 1 - y) * stride);
                        Marshal.Copy(p, row, 0, stride);
                        Buffer.BlockCopy(row, 0, xor, y * size * 4, size * 4);

                        // AND 掩码：alpha 为 0 的像素置 1（透明）
                        int maskRow = y * maskStride;
                        for (int x = 0; x < size; x++)
                        {
                            if (row[x * 4 + 3] == 0)
                                mask[maskRow + (x >> 3)] |= (byte)(0x80 >> (x & 7));
                        }
                    }
                }
                finally
                {
                    bmp.UnlockBits(data);
                }

                using (var ms = new MemoryStream())
                using (var bw = new BinaryWriter(ms))
                {
                    bw.Write((uint)40);        // biSize
                    bw.Write(size);            // biWidth
                    bw.Write(size * 2);        // biHeight（XOR + AND）
                    bw.Write((ushort)1);       // biPlanes
                    bw.Write((ushort)32);      // biBitCount
                    bw.Write((uint)0);         // BI_RGB
                    bw.Write((uint)xor.Length);
                    bw.Write(0); bw.Write(0); bw.Write((uint)0); bw.Write((uint)0);
                    bw.Write(xor);
                    bw.Write(mask);
                    bw.Flush();
                    return ms.ToArray();
                }
            }
        }
    }
}
