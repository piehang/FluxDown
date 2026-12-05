using System;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Interop;

namespace FluxDown.Core
{
    public static class ValidatorsAndUtils
    {
        private static readonly string[] ReservedWinNames = new string[]
        {
            "CON", "PRN", "AUX", "CLOCK$", "NUL",
            "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        };

        private static readonly char[] InvalidFileChars = new char[]
        {
            '\\', '/', ':', '*', '?', '"', '<', '>', '|'
        };

        public static string ValidateUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
                return "请输入下载链接";
            string trimmed = url.Trim();
            if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                return "仅支持 http:// 或 https:// 协议";

            Uri uri;
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out uri) || string.IsNullOrEmpty(uri.Host))
                return "URL 链接格式不正确";
            return string.Empty;
        }

        public static string ValidateFolderPath(string folder)
        {
            if (string.IsNullOrWhiteSpace(folder))
                return "目录不能为空";
            string normalized = folder.Replace('/', '\\').TrimEnd('\\');
            if (normalized.Length < 2 || normalized[1] != ':' || !char.IsLetter(normalized[0]))
                return "请输入完整绝对路径（如 D:\\Downloads）";

            string root = normalized.Substring(0, 2) + "\\";
            try { if (!Directory.Exists(root)) return "磁盘盘符不存在"; }
            catch { return "无法访问目标磁盘"; }

            if (normalized.Length > 245) return "目录路径过长";

            string[] parts = normalized.Split('\\');
            for (int i = 1; i < parts.Length; i++)
            {
                string p = parts[i];
                if (string.IsNullOrEmpty(p)) return "路径包含连续斜杠";
                if (p.IndexOfAny(InvalidFileChars) >= 0) return "文件夹包含非法字符";
            }
            return string.Empty;
        }

        public static string ValidateFileName(string fileName, string parentFolder = "")
        {
            if (string.IsNullOrWhiteSpace(fileName))
                return "文件名不能为空";
            if (fileName.StartsWith(" ") || fileName.EndsWith(" ") || fileName.EndsWith("."))
                return "文件名首尾不能有空格或句点";
            if (((parentFolder ?? "") + fileName).Length > 253)
                return "完整路径长度超过系统上限";
            int bad = fileName.IndexOfAny(InvalidFileChars);
            if (bad >= 0)
                return "文件名不可含字符 " + fileName[bad];

            string stem = fileName;
            int dot = fileName.IndexOf('.');
            if (dot >= 0) stem = fileName.Substring(0, dot);
            foreach (string r in ReservedWinNames)
            {
                if (string.Equals(fileName, r, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(stem, r, StringComparison.OrdinalIgnoreCase))
                    return "不能使用系统保留名 " + r;
            }
            return string.Empty;
        }

        public static string SanitizeFileName(string rawName)
        {
            if (string.IsNullOrWhiteSpace(rawName)) return string.Empty;
            string s = rawName.Trim().Trim('"', '\'');
            foreach (char c in InvalidFileChars)
                s = s.Replace(c, '_');
            s = s.Trim(' ', '.');
            if (s.Length > 180)
            {
                string ext = Path.GetExtension(s);
                string stem = Path.GetFileNameWithoutExtension(s);
                s = stem.Substring(0, Math.Max(1, 180 - ext.Length)) + ext;
            }
            return s;
        }

        public static string ExtractFileNameFromUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return string.Empty;
            try
            {
                string s = url.Trim();
                int hashIdx = s.IndexOf('#');
                if (hashIdx >= 0) s = s.Substring(0, hashIdx);

                // Check if query has response-content-disposition or filename=...
                int qIdx = s.IndexOf('?');
                if (qIdx >= 0)
                {
                    string query = s.Substring(qIdx + 1);
                    Match m = Regex.Match(WebUtility.UrlDecode(query) ?? "", @"filename\*?=(?:UTF-8'')?[""']?([^""'&;]+)", RegexOptions.IgnoreCase);
                    if (m.Success)
                    {
                        string qf = SanitizeFileName(m.Groups[1].Value);
                        if (!string.IsNullOrEmpty(qf)) return qf;
                    }
                    s = s.Substring(0, qIdx);
                }

                string decoded = WebUtility.UrlDecode(s) ?? s;
                decoded = decoded.Replace('\\', '/').TrimEnd('/');
                int schemeIdx = decoded.IndexOf("://", StringComparison.Ordinal);
                int start = schemeIdx >= 0 ? schemeIdx + 3 : 0;
                int slash = decoded.LastIndexOf('/');
                if (slash < start) return "download.bin";

                string name = SanitizeFileName(decoded.Substring(slash + 1));
                return string.IsNullOrEmpty(name) ? "download.bin" : name;
            }
            catch
            {
                return "download.bin";
            }
        }

        public static string ExtractFileNameFromContentDisposition(string headerValue)
        {
            if (string.IsNullOrWhiteSpace(headerValue)) return null;
            try
            {
                // RFC 5987 filename*=UTF-8''...
                Match mStar = Regex.Match(headerValue, @"filename\*\s*=\s*(?:UTF-8''|utf-8'')([^;\r\n]+)");
                if (mStar.Success)
                {
                    string decoded = Uri.UnescapeDataString(mStar.Groups[1].Value.Trim('"', ' '));
                    string clean = SanitizeFileName(decoded);
                    if (!string.IsNullOrEmpty(clean)) return clean;
                }
                Match mPlain = Regex.Match(headerValue, @"filename\s*=\s*""([^""]+)""|filename\s*=\s*([^;\s]+)", RegexOptions.IgnoreCase);
                if (mPlain.Success)
                {
                    string raw = mPlain.Groups[1].Success ? mPlain.Groups[1].Value : mPlain.Groups[2].Value;
                    string clean = SanitizeFileName(WebUtility.UrlDecode(raw) ?? raw);
                    if (!string.IsNullOrEmpty(clean)) return clean;
                }
            }
            catch { }
            return null;
        }

        public static string ExtractHostDisplay(string url)
        {
            Uri u;
            if (Uri.TryCreate(url, UriKind.Absolute, out u))
                return u.Host;
            return "";
        }

        public static string ComputeFileSha256(string path)
        {
            if (!File.Exists(path)) return null;
            using (var sha = SHA256.Create())
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920))
            {
                byte[] hash = sha.ComputeHash(fs);
                var sb = new StringBuilder(64);
                for (int i = 0; i < hash.Length; i++)
                    sb.Append(hash[i].ToString("x2"));
                return sb.ToString();
            }
        }

        public static string FormatBytes(long bytes)
        {
            if (bytes <= 0) return "0 B";
            if (bytes < 1024) return bytes + " B";
            double kb = bytes / 1024.0;
            if (kb < 1024) return kb.ToString(kb < 10 ? "0.00" : "0.0") + " KB";
            double mb = kb / 1024.0;
            if (mb < 1024) return mb.ToString(mb < 10 ? "0.00" : "0.0") + " MB";
            double gb = mb / 1024.0;
            return gb.ToString("0.00") + " GB";
        }

        public static string FormatEta(long remainingBytes, long speedBytesPerSec)
        {
            if (remainingBytes <= 0) return "00:00";
            if (speedBytesPerSec <= 0) return "--:--";
            long secs = remainingBytes / speedBytesPerSec;
            if (secs > 359999) return ">99h";
            if (secs >= 3600)
                return string.Format("{0:00}:{1:00}:{2:00}", secs / 3600, (secs % 3600) / 60, secs % 60);
            return string.Format("{0:00}:{1:00}", secs / 60, secs % 60);
        }

        public static string MakeUniqueFilePath(string folder, string fileName)
        {
            string full = Path.Combine(folder, fileName);
            if (!File.Exists(full)) return full;
            string stem = Path.GetFileNameWithoutExtension(fileName);
            string ext = Path.GetExtension(fileName);
            for (int i = 1; i < 1000; i++)
            {
                string candidate = Path.Combine(folder, string.Format("{0} ({1}){2}", stem, i, ext));
                if (!File.Exists(candidate)) return candidate;
            }
            return full;
        }

        // Modern Windows Explorer Folder Picker (IFileOpenDialog FOS_PICKFOLDERS)
        public static string PickFolderDialog(Window owner, string title, string initialFolder)
        {
            IFileOpenDialog dialog = null;
            try
            {
                dialog = (IFileOpenDialog)new FileOpenDialogRCW();
                uint opts;
                dialog.GetOptions(out opts);
                dialog.SetOptions(opts | 0x20u | 0x40u | 0x08u | 0x800u);
                if (!string.IsNullOrEmpty(title)) dialog.SetTitle(title);

                if (!string.IsNullOrWhiteSpace(initialFolder))
                {
                    string check = initialFolder.Replace('/', '\\');
                    while (!string.IsNullOrEmpty(check) && !Directory.Exists(check))
                        check = Path.GetDirectoryName(check.TrimEnd('\\'));
                    if (!string.IsNullOrEmpty(check) && Directory.Exists(check))
                    {
                        IShellItem item;
                        Guid g = typeof(IShellItem).GUID;
                        if (SHCreateItemFromParsingName(check, IntPtr.Zero, ref g, out item) == 0 && item != null)
                            dialog.SetFolder(item);
                    }
                }

                IntPtr hwnd = owner != null ? new WindowInteropHelper(owner).Handle : IntPtr.Zero;
                if (dialog.Show(hwnd) != 0) return null;

                IShellItem res;
                dialog.GetResult(out res);
                if (res == null) return null;
                string path;
                res.GetDisplayName(0x80058000u, out path);
                return string.IsNullOrWhiteSpace(path) ? null : (path.TrimEnd('\\') + "\\");
            }
            catch { return null; }
            finally
            {
                if (dialog != null && Marshal.IsComObject(dialog))
                    Marshal.FinalReleaseComObject(dialog);
            }
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
        private static extern int SHCreateItemFromParsingName(
            [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
            IntPtr pbc, ref Guid riid,
            [MarshalAs(UnmanagedType.Interface)] out IShellItem ppv);

        [ComImport, Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7")]
        private class FileOpenDialogRCW { }

        [ComImport, Guid("42f85136-db7e-439c-85f1-e4075d135fc8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFileOpenDialog
        {
            [PreserveSig] int Show(IntPtr parent);
            void SetFileTypes(uint cFileTypes, IntPtr rgFilterSpec);
            void SetFileTypeIndex(uint iFileType);
            void GetFileTypeIndex(out uint piFileType);
            void Advise(IntPtr pfde, out uint pdwCookie);
            void Unadvise(uint dwCookie);
            void SetOptions(uint fos);
            void GetOptions(out uint pfos);
            void SetDefaultFolder(IShellItem psi);
            void SetFolder(IShellItem psi);
            void GetFolder(out IShellItem ppsi);
            void GetCurrentSelection(out IShellItem ppsi);
            void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string pszName);
            void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string pszName);
            void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string pszTitle);
            void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string pszText);
            void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string pszLabel);
            void GetResult(out IShellItem ppsi);
            void AddPlace(IShellItem psi, int fdap);
            void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string pszDefaultExtension);
            void Close(int hr);
            void SetClientGuid(ref Guid guid);
            void ClearClientData();
            void SetFilter(IntPtr pFilter);
            void GetResults(out IntPtr ppenum);
            void GetSelectedItems(out IntPtr ppsai);
        }

        [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItem
        {
            void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
            void GetParent(out IShellItem ppsi);
            void GetDisplayName(uint sigdnName, [MarshalAs(UnmanagedType.LPWStr)] out string ppszName);
            void GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
            void Compare(IShellItem psi, uint hint, out int piOrder);
        }
    }
}
