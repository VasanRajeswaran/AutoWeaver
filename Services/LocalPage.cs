using System.IO;
namespace AutoWeaver.Services;
public static class LocalPage
{
    public static bool IsSupported(Uri uri) => uri.IsAbsoluteUri && uri.IsFile && !uri.IsUnc
        && string.IsNullOrEmpty(uri.Host) && string.IsNullOrEmpty(uri.Query)
        && new[] { ".html", ".htm", ".mhtml", ".mht" }.Contains(Path.GetExtension(uri.LocalPath), StringComparer.OrdinalIgnoreCase);
    public static string FromPath(string path)
    {
        var uri = new Uri(Path.GetFullPath(path.Trim().Trim('"')));
        if (!IsSupported(uri)) throw new InvalidDataException("Choose a local HTML or MHTML file on this computer.");
        if (!File.Exists(uri.LocalPath)) throw new FileNotFoundException("The local page could not be found.", uri.LocalPath);
        return uri.AbsoluteUri;
    }
}
