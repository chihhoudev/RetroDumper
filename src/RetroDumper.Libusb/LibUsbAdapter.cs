using RetroDumper.Core.Transport;

namespace RetroDumper.Libusb;

/// <summary>
/// libusb ベースの USB 経路への入口（Linux 向け）。
///
/// 呼び出し側に OS 判定を書かせずに済むよう、
/// プラットフォーム判定を <see cref="LibUsbAdapter"/> に閉じ込める。
/// 既存の UI 側からの参照を保つためクラス名・プロジェクト名は維持している。
///
/// **Windows では IsPresent が常に false を返し、Create は呼ばれない。**
/// </summary>
public static class LibUsbAdapter
{
    /// <summary>画面のポート一覧に出す名前。</summary>
    public const string EntryName = "USB (RetroFreak PCB-B)";

    private static bool IsSupportedOs => OperatingSystem.IsLinux();

    /// <summary>
    /// USB にアダプタが見えているか。
    ///
    /// 探索は VID/PID なので、USB ハブ経由でも直結でも同じように見つかる。
    /// </summary>
    public static bool IsPresent()
        => IsSupportedOs && LibUsbRfcaChannel.IsPresent();

    /// <summary>一覧で選ばれた名前が USB 経路のものか。</summary>
    public static bool Matches(string? entry)
        => IsSupportedOs && entry == EntryName;

    /// <summary>USB 経路の通り道を作る。</summary>
    public static IRfcaByteChannel Create()
    {
        if (!IsSupportedOs)
            throw new PlatformNotSupportedException("USB 経路は Linux / macOS 専用です。");

        return new LibUsbRfcaChannel();
    }
}
