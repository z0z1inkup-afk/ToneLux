using Microsoft.Win32;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace EarTrumpet.DataModel.ContextMenu
{
    public static class ContextMenuNative
    {
        private const uint PACKAGE_FILTER_HEAD = 0x00000010;
        private const int ERROR_SUCCESS = 0;
        private const int ERROR_INSUFFICIENT_BUFFER = 122;
        private const uint SHGFI_ICON = 0x000000100;
        private const uint SHGFI_SMALLICON = 0x000000001;
        private const uint SHGFI_USEFILEATTRIBUTES = 0x000000010;
        private const uint FILE_ATTRIBUTE_NORMAL = 0x00000080;
        private const uint FILE_ATTRIBUTE_DIRECTORY = 0x00000010;

        [StructLayout(LayoutKind.Sequential)]
        private struct SHFILEINFO
        {
            public IntPtr hIcon;
            public int iIcon;
            public uint dwAttributes;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szDisplayName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
            public string szTypeName;
        }

        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
        private static extern int SHLoadIndirectString(
            string pszSource,
            StringBuilder pszOutBuf,
            uint cchOutBuf,
            IntPtr ppvReserved);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern int OpenPackageInfoByFullName(
            string packageFullName,
            uint reserved,
            out IntPtr packageInfoReference);

        [DllImport("kernel32.dll")]
        private static extern int GetPackageInfo(
            IntPtr packageInfoReference,
            uint flags,
            ref uint bufferLength,
            IntPtr buffer,
            out uint count);

        [DllImport("kernel32.dll")]
        private static extern int ClosePackageInfo(IntPtr packageInfoReference);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern uint GetPrivateProfileString(
            string lpAppName,
            string lpKeyName,
            string lpDefault,
            StringBuilder lpReturnedString,
            uint nSize,
            string lpFileName);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern uint ExtractIconEx(
            string lpszFile,
            int nIconIndex,
            IntPtr[] phiconLarge,
            IntPtr[] phiconSmall,
            uint nIcons);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SHGetFileInfo(
            string pszPath,
            uint dwFileAttributes,
            ref SHFILEINFO psfi,
            uint cbFileInfo,
            uint uFlags);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        [ComImport]
        [Guid("00021401-0000-0000-C000-000000000046")]
        private class ShellLinkCoClass
        {
        }

        [ComImport]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        [Guid("000214F9-0000-0000-C000-000000000000")]
        private interface IShellLinkW
        {
            void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, IntPtr pfd, uint fFlags);
            void GetIDList(out IntPtr ppidl);
            void SetIDList(IntPtr pidl);
            void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxName);
            void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
            void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);
            void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
            void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);
            void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
            void GetHotkey(out short pwHotkey);
            void SetHotkey(short wHotkey);
            void GetShowCmd(out int piShowCmd);
            void SetShowCmd(int iShowCmd);
            void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cchIconPath, out int piIcon);
            void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
            void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
            void Resolve(IntPtr hwnd, uint fFlags);
            void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
        }

        [ComImport]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        [Guid("0000010B-0000-0000-C000-000000000000")]
        private interface IPersistFile
        {
            void GetClassID(out Guid pClassID);
            [PreserveSig] int IsDirty();
            void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
            void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
            void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
            void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
        }

        public static bool IsWindows11()
        {
            try
            {
                var view = Environment.Is64BitOperatingSystem ? RegistryView.Registry64 : RegistryView.Registry32;
                using (var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view))
                using (var key = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", false))
                {
                    if (key != null)
                    {
                        var buildStr = key.GetValue("CurrentBuildNumber") as string;
                        if (int.TryParse(buildStr, out int build))
                        {
                            return build >= 22000;
                        }
                    }
                }
            }
            catch
            {
            }
            return false;
        }

        public static string ResolveIndirectString(string input)
        {
            if (string.IsNullOrWhiteSpace(input))
            {
                return input;
            }

            if (!input.StartsWith("@", StringComparison.Ordinal))
            {
                return input;
            }

            var sb = new StringBuilder(1024);
            int hr = SHLoadIndirectString(input, sb, (uint)sb.Capacity, IntPtr.Zero);
            if (hr == unchecked((int)0x80073B17) && input.IndexOf("ms-resource:", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                var alt = input.Replace("ms-resource:", "ms-resource:Resources/");
                sb.Clear();
                hr = SHLoadIndirectString(alt, sb, (uint)sb.Capacity, IntPtr.Zero);
            }

            if (hr >= 0 && sb.Length > 0)
            {
                return sb.ToString();
            }

            return input;
        }

        public static string ResolvePackageResource(string packageFullName, string resourceUri)
        {
            if (string.IsNullOrWhiteSpace(packageFullName) || string.IsNullOrWhiteSpace(resourceUri))
            {
                return null;
            }

            string formatted = "@{" + packageFullName + "? " + resourceUri + "}";
            var sb = new StringBuilder(1024);
            int hr = SHLoadIndirectString(formatted, sb, (uint)sb.Capacity, IntPtr.Zero);
            if (hr == unchecked((int)0x80073B17))
            {
                string altUri = resourceUri.Replace("ms-resource:", "ms-resource:Resources/");
                formatted = "@{" + packageFullName + "? " + altUri + "}";
                sb.Clear();
                hr = SHLoadIndirectString(formatted, sb, (uint)sb.Capacity, IntPtr.Zero);
            }

            return hr >= 0 && sb.Length > 0 ? sb.ToString() : null;
        }

        public static string TryGetPackageInstallPath(string packageFullName)
        {
            if (string.IsNullOrWhiteSpace(packageFullName))
            {
                return null;
            }

            IntPtr pkgRef = IntPtr.Zero;
            IntPtr buffer = IntPtr.Zero;
            try
            {
                int err = OpenPackageInfoByFullName(packageFullName, 0, out pkgRef);
                if (err == ERROR_SUCCESS && pkgRef != IntPtr.Zero)
                {
                    uint bufferLen = 0;
                    uint count = 0;
                    err = GetPackageInfo(pkgRef, PACKAGE_FILTER_HEAD, ref bufferLen, IntPtr.Zero, out count);
                    if (err == ERROR_INSUFFICIENT_BUFFER && bufferLen > 0)
                    {
                        buffer = Marshal.AllocHGlobal((int)bufferLen);
                        err = GetPackageInfo(pkgRef, PACKAGE_FILTER_HEAD, ref bufferLen, buffer, out count);
                        if (err == ERROR_SUCCESS && count > 0)
                        {
                            // PACKAGE_INFO 结构体中：reserved(uint32), flags(uint32), path(PWSTR/IntPtr)
                            // 在 32 位和 64 位进程中 path 指针均位于偏移 8 字节处
                            IntPtr pathPtr = Marshal.ReadIntPtr(buffer, 8);
                            if (pathPtr != IntPtr.Zero)
                            {
                                string path = Marshal.PtrToStringUni(pathPtr);
                                if (!string.IsNullOrEmpty(path) && Directory.Exists(path))
                                {
                                    return path;
                                }
                            }
                        }
                    }
                }
            }
            catch
            {
            }
            finally
            {
                if (buffer != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(buffer);
                }
                if (pkgRef != IntPtr.Zero)
                {
                    ClosePackageInfo(pkgRef);
                }
            }

            // 回退方案：读取 64 位注册表视图中的 PackageRepository
            try
            {
                var view = Environment.Is64BitOperatingSystem ? RegistryView.Registry64 : RegistryView.Registry32;
                using (var baseKey = RegistryKey.OpenBaseKey(RegistryHive.ClassesRoot, view))
                using (var key = baseKey.OpenSubKey(@"Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\PackageRepository\Packages\" + packageFullName, false))
                {
                    string path = key?.GetValue("Path") as string;
                    if (!string.IsNullOrEmpty(path) && Directory.Exists(path))
                    {
                        return path;
                    }
                }
            }
            catch
            {
            }

            return null;
        }

        public static string GetSendToLocalizedName(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return null;
            }

            try
            {
                string dir = Path.GetDirectoryName(filePath);
                string fileName = Path.GetFileName(filePath);
                string desktopIni = Path.Combine(dir ?? string.Empty, "desktop.ini");
                if (File.Exists(desktopIni) && !string.IsNullOrEmpty(fileName))
                {
                    var sb = new StringBuilder(512);
                    GetPrivateProfileString("LocalizedFileNames", fileName, string.Empty, sb, (uint)sb.Capacity, desktopIni);
                    string raw = sb.ToString();
                    if (!string.IsNullOrWhiteSpace(raw))
                    {
                        return ResolveIndirectString(raw);
                    }
                }
            }
            catch
            {
            }

            return null;
        }

        private static readonly ConcurrentDictionary<string, ImageSource> s_iconCache =
            new ConcurrentDictionary<string, ImageSource>(StringComparer.OrdinalIgnoreCase);
        private static readonly SemaphoreSlim s_iconLoadSemaphore = new SemaphoreSlim(4, 4);

        [ThreadStatic]
        private static Dictionary<string, bool> t_scanFileExistsCache;

        internal static void BeginScanCache()
        {
            t_scanFileExistsCache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        }

        internal static void EndScanCache()
        {
            t_scanFileExistsCache = null;
        }

        private static string BuildIconCacheKey(string iconLocation, string fallbackFilePath, string fallbackExtension)
        {
            return (iconLocation ?? string.Empty) + "|" + (fallbackFilePath ?? string.Empty) + "|" + (fallbackExtension ?? string.Empty);
        }

        public static bool TryGetCachedIcon(string iconLocation, string fallbackFilePath, string fallbackExtension, out ImageSource icon)
        {
            string key = BuildIconCacheKey(iconLocation, fallbackFilePath, fallbackExtension);
            return s_iconCache.TryGetValue(key, out icon);
        }

        public static async Task<ImageSource> LoadWpfIconAsync(string iconLocation, string fallbackFilePath, string fallbackExtension)
        {
            ImageSource cached;
            if (TryGetCachedIcon(iconLocation, fallbackFilePath, fallbackExtension, out cached))
            {
                return cached;
            }

            await s_iconLoadSemaphore.WaitAsync().ConfigureAwait(false);
            try
            {
                return await Task.Run(() => LoadWpfIcon(iconLocation, fallbackFilePath, fallbackExtension)).ConfigureAwait(false);
            }
            finally
            {
                s_iconLoadSemaphore.Release();
            }
        }

        public static ImageSource LoadWpfIcon(string iconLocation, string fallbackFilePath, string fallbackExtension)
        {
            string cacheKey = BuildIconCacheKey(iconLocation, fallbackFilePath, fallbackExtension);
            if (s_iconCache.TryGetValue(cacheKey, out ImageSource cached))
            {
                return cached;
            }

            ImageSource loaded = LoadWpfIconCore(iconLocation, fallbackFilePath, fallbackExtension);
            if (loaded != null)
            {
                loaded.Freeze();
            }
            s_iconCache[cacheKey] = loaded;
            return loaded;
        }

        private static ImageSource LoadWpfIconCore(string iconLocation, string fallbackFilePath, string fallbackExtension)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(iconLocation))
                {
                    string trimmed = iconLocation.Trim().Trim('"');
                    if (trimmed.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
                        trimmed.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                        trimmed.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase))
                    {
                        if (File.Exists(trimmed))
                        {
                            var bmp = new BitmapImage();
                            bmp.BeginInit();
                            bmp.CacheOption = BitmapCacheOption.OnLoad;
                            bmp.DecodePixelWidth = 20;
                            bmp.UriSource = new Uri(trimmed, UriKind.Absolute);
                            bmp.EndInit();
                            bmp.Freeze();
                            return bmp;
                        }
                    }

                    ParseIconLocation(trimmed, out string filePath, out int index);
                    if (!string.IsNullOrEmpty(filePath))
                    {
                        filePath = Environment.ExpandEnvironmentVariables(filePath);
                        ImageSource extracted = TryExtractIconSource(filePath, index);
                        if (extracted != null)
                        {
                            return extracted;
                        }
                    }
                }

                if (!string.IsNullOrWhiteSpace(fallbackFilePath))
                {
                    string expanded = Environment.ExpandEnvironmentVariables(fallbackFilePath.Trim().Trim('"'));
                    if (File.Exists(expanded) || Directory.Exists(expanded))
                    {
                        ImageSource shellIcon = TryGetShellFileIcon(expanded, false);
                        if (shellIcon != null)
                        {
                            return shellIcon;
                        }
                    }
                }

                if (!string.IsNullOrWhiteSpace(fallbackExtension))
                {
                    ImageSource extIcon = TryGetShellFileIcon(fallbackExtension, true);
                    if (extIcon != null)
                    {
                        return extIcon;
                    }
                }
            }
            catch
            {
            }

            return null;
        }

        private static void ParseIconLocation(string location, out string filePath, out int index)
        {
            filePath = location;
            index = 0;

            int comma = location.LastIndexOf(',');
            if (comma > 0)
            {
                string right = location.Substring(comma + 1).Trim();
                if (int.TryParse(right, out int parsed))
                {
                    filePath = location.Substring(0, comma).Trim().Trim('"');
                    index = parsed;
                }
            }
        }

        private static ImageSource TryExtractIconSource(string filePath, int iconIndex)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return null;
            }

            IntPtr[] smallIcons = new IntPtr[1];
            IntPtr[] largeIcons = new IntPtr[1];
            try
            {
                uint count = ExtractIconEx(filePath, iconIndex, largeIcons, smallIcons, 1);
                IntPtr hIcon = smallIcons[0] != IntPtr.Zero ? smallIcons[0] : largeIcons[0];
                if (count > 0 && hIcon != IntPtr.Zero)
                {
                    var src = Imaging.CreateBitmapSourceFromHIcon(
                        hIcon,
                        Int32Rect.Empty,
                        BitmapSizeOptions.FromWidthAndHeight(20, 20));
                    src.Freeze();
                    return src;
                }
            }
            catch
            {
            }
            finally
            {
                if (smallIcons[0] != IntPtr.Zero) DestroyIcon(smallIcons[0]);
                if (largeIcons[0] != IntPtr.Zero) DestroyIcon(largeIcons[0]);
            }

            return null;
        }

        private static ImageSource TryGetShellFileIcon(string pathOrExtension, bool useFileAttributes)
        {
            var shfi = new SHFILEINFO();
            uint flags = SHGFI_ICON | SHGFI_SMALLICON;
            uint attrs = 0;
            if (useFileAttributes)
            {
                flags |= SHGFI_USEFILEATTRIBUTES;
                attrs = pathOrExtension.Equals("Folder", StringComparison.OrdinalIgnoreCase)
                    ? FILE_ATTRIBUTE_DIRECTORY
                    : FILE_ATTRIBUTE_NORMAL;
            }

            try
            {
                IntPtr res = SHGetFileInfo(pathOrExtension, attrs, ref shfi, (uint)Marshal.SizeOf(typeof(SHFILEINFO)), flags);
                if (res != IntPtr.Zero && shfi.hIcon != IntPtr.Zero)
                {
                    var src = Imaging.CreateBitmapSourceFromHIcon(
                        shfi.hIcon,
                        Int32Rect.Empty,
                        BitmapSizeOptions.FromWidthAndHeight(20, 20));
                    src.Freeze();
                    return src;
                }
            }
            catch
            {
            }
            finally
            {
                if (shfi.hIcon != IntPtr.Zero)
                {
                    DestroyIcon(shfi.hIcon);
                }
            }

            return null;
        }

        public static bool FileOrCommandExists(string rawPath)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                return false;
            }

            string cacheKey = rawPath.Trim();
            Dictionary<string, bool> scanCache = t_scanFileExistsCache;
            bool cachedExists;
            if (scanCache != null && scanCache.TryGetValue(cacheKey, out cachedExists))
            {
                return cachedExists;
            }

            bool exists = FileOrCommandExistsCore(rawPath);
            if (scanCache != null)
            {
                scanCache[cacheKey] = exists;
            }
            return exists;
        }

        private static bool FileOrCommandExistsCore(string rawPath)
        {
            string expanded = Environment.ExpandEnvironmentVariables(rawPath.Trim().Trim('"'));
            if (string.IsNullOrWhiteSpace(expanded))
            {
                return false;
            }

            if (Path.IsPathRooted(expanded))
            {
                return CheckRootedPathExists(expanded);
            }

            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string sys32 = Path.Combine(winDir, "System32");
            string sysNative = Path.Combine(winDir, "Sysnative");

            if (CheckFileNameInDir(sysNative, expanded) ||
                CheckFileNameInDir(sys32, expanded) ||
                CheckFileNameInDir(winDir, expanded))
            {
                return true;
            }

            string pathEnv = Environment.GetEnvironmentVariable("PATH");
            if (!string.IsNullOrEmpty(pathEnv))
            {
                foreach (string dir in pathEnv.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string trimmedDir = dir.Trim().Trim('"');
                    if (string.IsNullOrEmpty(trimmedDir))
                    {
                        continue;
                    }

                    if (CheckFileNameInDir(trimmedDir, expanded))
                    {
                        return true;
                    }

                    if (Environment.Is64BitOperatingSystem &&
                        trimmedDir.StartsWith(sys32, StringComparison.OrdinalIgnoreCase))
                    {
                        string altDir = sysNative + trimmedDir.Substring(sys32.Length);
                        if (CheckFileNameInDir(altDir, expanded))
                        {
                            return true;
                        }
                    }
                }
            }

            string exeName = Path.HasExtension(expanded) ? expanded : expanded + ".exe";
            var view = Environment.Is64BitOperatingSystem ? RegistryView.Registry64 : RegistryView.Registry32;
            foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
            {
                try
                {
                    using (var baseKey = RegistryKey.OpenBaseKey(hive, view))
                    using (var appPathKey = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\" + exeName, false))
                    {
                        string target = appPathKey?.GetValue(string.Empty) as string;
                        if (!string.IsNullOrWhiteSpace(target))
                        {
                            string expTarget = Environment.ExpandEnvironmentVariables(target.Trim().Trim('"'));
                            if (CheckRootedPathExists(expTarget))
                            {
                                return true;
                            }
                        }
                    }
                }
                catch
                {
                }
            }

            return false;
        }

        private static bool CheckRootedPathExists(string expandedPath)
        {
            if (File.Exists(expandedPath) || Directory.Exists(expandedPath))
            {
                return true;
            }

            if (Environment.Is64BitOperatingSystem)
            {
                string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                string sys32 = Path.Combine(winDir, "System32");
                if (expandedPath.StartsWith(sys32 + "\\", StringComparison.OrdinalIgnoreCase))
                {
                    string sysNativePath = Path.Combine(winDir, "Sysnative") + expandedPath.Substring(sys32.Length);
                    if (File.Exists(sysNativePath) || Directory.Exists(sysNativePath))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static bool CheckFileNameInDir(string dir, string fileName)
        {
            try
            {
                string candidate = Path.Combine(dir, fileName);
                if (File.Exists(candidate))
                {
                    return true;
                }
                if (!Path.HasExtension(fileName) && File.Exists(candidate + ".exe"))
                {
                    return true;
                }
            }
            catch
            {
            }
            return false;
        }

        public static string TryResolveShortcutTarget(string lnkPath)
        {
            if (string.IsNullOrWhiteSpace(lnkPath) || !File.Exists(lnkPath))
            {
                return null;
            }

            object comObj = null;
            try
            {
                comObj = new ShellLinkCoClass();
                var persist = (IPersistFile)comObj;
                persist.Load(lnkPath, 0);
                var link = (IShellLinkW)comObj;
                var sb = new StringBuilder(520);
                link.GetPath(sb, sb.Capacity, IntPtr.Zero, 0);
                string target = sb.ToString();
                return string.IsNullOrWhiteSpace(target) ? null : target;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (comObj != null && Marshal.IsComObject(comObj))
                {
                    Marshal.ReleaseComObject(comObj);
                }
            }
        }

        public static void RestartExplorer()
        {
            try
            {
                var processes = Process.GetProcessesByName("explorer");
                foreach (var p in processes)
                {
                    try
                    {
                        p.Kill();
                        p.WaitForExit(1500);
                    }
                    catch
                    {
                    }
                    finally
                    {
                        p.Dispose();
                    }
                }

                Thread.Sleep(500);
                if (Process.GetProcessesByName("explorer").Length == 0)
                {
                    Process.Start("explorer.exe");
                }
            }
            catch
            {
            }
        }

        public static bool OpenInRegedit(string fullRegistryPath)
        {
            if (string.IsNullOrWhiteSpace(fullRegistryPath))
            {
                return false;
            }

            try
            {
                var view = Environment.Is64BitOperatingSystem ? RegistryView.Registry64 : RegistryView.Registry32;
                using (var hkcu = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view))
                using (var key = hkcu.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Applets\Regedit", true))
                {
                    key?.SetValue("LastKey", fullRegistryPath, RegistryValueKind.String);
                }

                Process.Start(new ProcessStartInfo("regedit.exe") { UseShellExecute = true });
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static bool OpenFileLocation(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return false;
            }

            try
            {
                string expanded = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
                if (File.Exists(expanded))
                {
                    Process.Start("explorer.exe", "/select,\"" + expanded + "\"");
                    return true;
                }
                if (Directory.Exists(expanded))
                {
                    Process.Start("explorer.exe", "\"" + expanded + "\"");
                    return true;
                }
            }
            catch
            {
            }

            return false;
        }
    }
}
