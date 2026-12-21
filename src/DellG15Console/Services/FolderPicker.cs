using System.Runtime.InteropServices;
using System.Text;

namespace DellG15Console.Services;

/// <summary>
/// Win32 目录浏览对话框（SHBrowseForFolder），不引入 WinForms 程序集，
/// 避免与 WPF 的 System.Windows.Media / Controls 命名空间产生类型歧义。
/// </summary>
public static class FolderPicker
{
    private const int BIF_RETURNONLYFSDIRS = 0x0001;
    private const int BIF_NEWDIALOGSTYLE = 0x0040;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct BROWSEINFO
    {
        public IntPtr hwndOwner;
        public IntPtr pidlRoot;
        public string pszDisplayName;
        public string lpszTitle;
        public uint ulFlags;
        public IntPtr lpfn;
        public IntPtr lParam;
        public int iImage;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHBrowseForFolder(ref BROWSEINFO lpbi);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SHGetPathFromIDList(IntPtr pidl, StringBuilder pszPath);

    [DllImport("ole32.dll")]
    private static extern void CoTaskMemFree(IntPtr pv);

    /// <summary>弹出目录选择框，返回选中目录；取消返回 null。</summary>
    public static string? Show(string title, IntPtr owner)
    {
        var bi = new BROWSEINFO
        {
            hwndOwner = owner,
            pszDisplayName = new string('\0', 260),
            lpszTitle = title,
            ulFlags = BIF_RETURNONLYFSDIRS | BIF_NEWDIALOGSTYLE
        };

        IntPtr pidl = SHBrowseForFolder(ref bi);
        if (pidl == IntPtr.Zero) return null;

        try
        {
            var sb = new StringBuilder(260);
            return SHGetPathFromIDList(pidl, sb) ? sb.ToString() : null;
        }
        finally
        {
            CoTaskMemFree(pidl);
        }
    }
}
