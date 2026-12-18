using System;
using System.IO;
using System.Runtime.InteropServices;

namespace CodexUsageOverlay
{
    internal static class ZstdRollout
    {
        private const string ArchiveLibrary = "archiveint.dll";
        private const int ZstdFilter = 14;

        internal static void Read(string path, byte[] buffer, Action<int> consume)
        {
            try
            {
                ReadNative(path, buffer, consume);
            }
            catch (DllNotFoundException ex)
            {
                throw new IOException("当前 Windows 版本缺少会话日志解压组件。", ex);
            }
            catch (EntryPointNotFoundException ex)
            {
                throw new IOException("当前 Windows 版本的解压组件不支持压缩会话日志。", ex);
            }
        }

        private static void ReadNative(string path, byte[] buffer, Action<int> consume)
        {
            IntPtr reader = archive_read_new();
            if (reader == IntPtr.Zero)
                throw new IOException("无法初始化压缩会话日志读取器。");

            try
            {
                Check(archive_read_support_filter_zstd(reader));
                Check(archive_read_support_format_raw(reader));
                Check(archive_read_open_filename_w(reader, path, new UIntPtr((uint)buffer.Length)));
                if (archive_filter_code(reader, 0) != ZstdFilter)
                    throw new IOException("会话日志的压缩格式与文件名不匹配。");
                IntPtr entry;
                Check(archive_read_next_header(reader, out entry));
                while (true)
                {
                    long count = archive_read_data(reader, buffer, new UIntPtr((uint)buffer.Length)).ToInt64();
                    if (count == 0)
                        return;
                    if (count < 0)
                        throw new IOException("无法完整解压 Codex 会话日志。");
                    consume((int)count);
                }
            }
            finally
            {
                archive_read_free(reader);
            }
        }

        private static void Check(int result)
        {
            if (result != 0)
                throw new IOException("无法打开或解压 Codex 会话日志。");
        }

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(ArchiveLibrary, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr archive_read_new();
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(ArchiveLibrary, CallingConvention = CallingConvention.Cdecl)]
        private static extern int archive_read_support_filter_zstd(IntPtr reader);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(ArchiveLibrary, CallingConvention = CallingConvention.Cdecl)]
        private static extern int archive_read_support_format_raw(IntPtr reader);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(ArchiveLibrary, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int archive_read_open_filename_w(IntPtr reader, string path, UIntPtr blockSize);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(ArchiveLibrary, CallingConvention = CallingConvention.Cdecl)]
        private static extern int archive_filter_code(IntPtr reader, int filter);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(ArchiveLibrary, CallingConvention = CallingConvention.Cdecl)]
        private static extern int archive_read_next_header(IntPtr reader, out IntPtr entry);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(ArchiveLibrary, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr archive_read_data(IntPtr reader, [Out] byte[] buffer, UIntPtr size);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(ArchiveLibrary, CallingConvention = CallingConvention.Cdecl)]
        private static extern int archive_read_free(IntPtr reader);
    }
}
