namespace HaishinKit;

internal static class NativeLibraryNames
{
#if WINDOWS
    internal const string Aom = "hkaom.dll";
    // Studio's resolver matches the Windows SRT import name exactly.
    internal const string Srt = "srt.dll";
    internal const string Opus = "libopus.dll";
    internal const string Vpx = "hkvpx.dll";
    internal const string Sqlite = "winsqlite3.dll";
    internal const string Pag = "libpag.dll";
#else
    internal const string Aom = "hkaom";
    internal const string Srt = "srt";
    internal const string Opus = "libopus";
    internal const string Vpx = "hkvpx";
    internal const string Sqlite = "sqlite3";
    internal const string Pag = "pag";
#endif
}