using System.IO;
using System.Reflection;

namespace YtbDownloader.Config;

/// <summary>設定ファイルがない初回起動向けに、同梱の設定例を書き出す。</summary>
public static class DefaultConfig
{
    private const string ResourceName = "YtbDownloader.config.example.toml";

    /// <summary>ファイルがなければ作成する。既存のファイルは変更しない。</summary>
    public static bool WriteIfMissing(string path)
    {
        if (File.Exists(path))
            return false;

        using Stream source = typeof(DefaultConfig).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException("同梱の設定例が見つかりません。");
        using var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        source.CopyTo(target);
        return true;
    }
}
