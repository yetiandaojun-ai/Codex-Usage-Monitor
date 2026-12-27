using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace UsageDesk;

internal static class LocalTitles
{
    private const int ReadOnly = 1, Row = 100, Done = 101;
    private const string Sqlite = "winsqlite3.dll";
    private const string Query = """
        SELECT id, substr(title, 1, 192)
        FROM threads
        WHERE updated_at >= CAST(strftime('%s','now','-31 days') AS INTEGER)
          AND id IS NOT NULL AND title IS NOT NULL AND title <> ''
        """;

    static int ParseVersion(string file)
    {
        var name = Path.GetFileNameWithoutExtension(file);
        return name.StartsWith("state_", StringComparison.OrdinalIgnoreCase) && int.TryParse(name[6..], NumberStyles.None, CultureInfo.InvariantCulture, out var version) ? version : 0;
    }

    // Only called when the local title display is enabled. Never cache titles on disk.
    public static Dictionary<string, string> Read()
    {
        var titles = new Dictionary<string, string>(StringComparer.Ordinal);
        IntPtr db = IntPtr.Zero, stmt = IntPtr.Zero;
        try
        {
            var path = Directory.EnumerateFiles(Paths.Home, "state_*.sqlite", SearchOption.TopDirectoryOnly)
                .Select(file => (File: file, Version: ParseVersion(file)))
                .Where(x => x.Version > 0)
                .OrderByDescending(x => x.Version)
                .Select(x => x.File).FirstOrDefault();
            if (path == null || sqlite3_open_v2(path, out db, ReadOnly, IntPtr.Zero) != 0)
                return titles;
            if (sqlite3_prepare_v2(db, Query, -1, out stmt, IntPtr.Zero) != 0)
                return titles;
            int result;
            while ((result = sqlite3_step(stmt)) == Row)
            {
                var id = Marshal.PtrToStringUni(sqlite3_column_text16(stmt, 0));
                var text = Marshal.PtrToStringUni(sqlite3_column_text16(stmt, 1));
                if (string.IsNullOrEmpty(id) || string.IsNullOrWhiteSpace(text))
                    continue;
                var title = Regex.Replace(text, @"[\s\p{Cc}]+", " ").Trim();
                if (title.Length == 0)
                    continue;
                var offsets = StringInfo.ParseCombiningCharacters(title);
                titles[Json.Hash(id)] = offsets.Length > 48 ? title[..offsets[47]] + "…" : title;
            }
            if (result != Done)
                titles.Clear();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException
            or BadImageFormatException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            titles.Clear();
        }
        finally
        {
            if (stmt != IntPtr.Zero)
                sqlite3_finalize(stmt);
            if (db != IntPtr.Zero)
                sqlite3_close(db);
        }
        return titles;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Sqlite, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string filename,
        out IntPtr db, int flags, IntPtr vfs);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Sqlite, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_prepare_v2(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql,
        int length, out IntPtr stmt, IntPtr tail);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Sqlite, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_step(IntPtr stmt);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Sqlite, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern IntPtr sqlite3_column_text16(IntPtr stmt, int column);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Sqlite, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_finalize(IntPtr stmt);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Sqlite, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_close(IntPtr db);
}
