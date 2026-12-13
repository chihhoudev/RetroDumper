using System.Collections.ObjectModel;
using System.IO;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using RetroDumper.Core.Database;
using RetroDumper.Core.Dumping;
using RetroDumper.Core.Gb;
using RetroDumper.Core.Gba;
using RetroDumper.Core.Nes;
using RetroDumper.Core.Probe;
using RetroDumper.Core.Sms;
using RetroDumper.Core.Snes;
using RetroDumper.Core.Transport;
using RetroDumper.Core.Util;
using RetroDumper.Mac;
using RetroDumper.Libusb;

namespace RetroDumper.Ui;

public partial class MainWindow : Window
{
    private RfcaLink? _link;
    private CancellationTokenSource? _cts;
    private CartridgeInfo? _info;
    private ICartridgeDumper? _activeDumper;

    /// <summary>GBA の ROM 先頭アドレス。採取で判明したら設定する。</summary>
    private uint? _gbaRomBase;

    /// <summary>
    /// XAML の解析が終わって全コントロールが揃ったか。
    ///
    /// CheckBox の IsChecked="True" は解析中に Checked を発火させるため、
    /// XAML 上で後ろに書かれたコントロール（LogBox など）はまだ null。
    /// イベントハンドラはこのフラグが立つまで何もしない。
    /// </summary>
    private bool _uiReady;

    private readonly ObservableCollection<DetailRow> _details = [];
    private readonly ObservableCollection<string> _warnings = [];

    /// <summary>マッパー上書きコンボの中身。null は「自動判定」。</summary>
    private static readonly (string Label, SnesMapper? Value)[] MapperChoices =
    [
        ("自動判定", null),
        ("LoROM", SnesMapper.LoRom),
        ("HiROM", SnesMapper.HiRom),
        ("ExHiROM", SnesMapper.ExHiRom),
        ("LoROM + SA-1", SnesMapper.Sa1),
        ("LoROM + S-DD1", SnesMapper.Sdd1),
        ("HiROM + SPC7110", SnesMapper.Spc7110),
    ];

    /// <summary>ファミコンのマッパー候補。先頭は「自動（データベース）」。</summary>
    private static readonly (string Label, int? Number)[] NesMapperChoices =
    [
        ("自動（総当たりで特定）", null),
        .. NesMapper.All.Select(m => ($"{m.Number}: {m.Name}", (int?)m.Number)),
    ];

    public MainWindow()
    {
        // **AvaloniaXamlLoader.Load では x:Name のフィールドが埋まらない。**
        // 生成される InitializeComponent が、読み込みと紐付けの両方を行う。
        InitializeComponent();

        if (AppVersion is { Length: > 0 } version)
            Title = $"{Title}  {version}";

        InitializeGbaSaveTypes();

        DetailsGrid.ItemsSource = _details;
        WarningsList.ItemsSource = _warnings;

        DumperCombo.ItemsSource = DumperRegistry.Selectable;
        DumperCombo.SelectedIndex = 0;
        DumperCombo.SelectionChanged += (_, _) => UpdateReadiness();

        SnesMapperCombo.ItemsSource = MapperChoices.Select(c => c.Label).ToList();
        SnesMapperCombo.SelectedIndex = 0;

        NesMapperCombo.ItemsSource = NesMapperChoices.Select(c => c.Label).ToList();
        NesMapperCombo.SelectedIndex = 0;

        _uiReady = true;

        RefreshPorts();
        Log("RetroDumper 起動。レトロフリーク カートリッジアダプタを USB で PC に接続してください。");
        Log("アダプタ背面 2 ポートのうち、吸い出し機側（USB ハブでない方）を PC に挿します。");
    }

    // ==================================================================
    // 接続
    // ==================================================================

    private void RefreshPorts_Click(object? sender, RoutedEventArgs e) => RefreshPorts();

    private void RefreshPorts()
    {
        string? current = PortCombo.SelectedItem as string;
        var ports = RfcaLink.EnumeratePorts().OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();

        Log($"利用可能なシリアルポート: {(ports.Count == 0 ? "なし" : string.Join(", ", ports))}");

        // macOS ではアダプタのシリアルポートが生えないので、USB の口を足す。
        // CDC functional descriptor が無く ACM ドライバが結合しないためで、
        // 代わりに USB のバルク転送を直に使う。
        if (MacUsbAdapter.IsPresent())
        {
            ports.Add(MacUsbAdapter.EntryName);
            Log($"USB でアダプタを見つけました: {MacUsbAdapter.EntryName}");
        }
        else if (LibUsbAdapter.IsPresent())
        {
            ports.Add(LibUsbAdapter.EntryName);
            Log($"USB でアダプタを見つけました: {LibUsbAdapter.EntryName}");
        }

        PortCombo.ItemsSource = ports;

        if (current is not null && ports.Contains(current))
            PortCombo.SelectedItem = current;
        else if (ports.Count > 0)
            PortCombo.SelectedIndex = ports.Count - 1;
    }

    /// <summary>
    /// 選ばれた口に合う繋ぎ方をする。
    ///
    /// シリアルの場合は従来どおりポート名を渡す。バッファの大きさや
    /// 待ち時間の既定値は RfcaLink が持っているので、こちらでは触らない。
    /// </summary>
    private static RfcaLink CreateLink(string entry)
    {
        if (MacUsbAdapter.Matches(entry))
            return new RfcaLink(MacUsbAdapter.Create());
        if (LibUsbAdapter.Matches(entry))
            return new RfcaLink(LibUsbAdapter.Create());
        
        return new RfcaLink(entry); 
    }

    private async void AutoDetectPort_Click(object? sender, RoutedEventArgs e)
    {
        if (_link is not null)
        {
            Log("先に切断してください。");
            return;
        }

        SetBusy(true);
        AutoDetectPortButton.IsEnabled = false;

        try
        {
            // macOS では USB を先に見る。
            // シリアルポートが生えないので総当たりしても見つからない。
            if (MacUsbAdapter.IsPresent())
            {
                RefreshPorts();
                PortCombo.SelectedItem = MacUsbAdapter.EntryName;
                Log($"USB でアダプタを検出しました。接続します。");
                Connect_Click(sender, e);
                return;
            }
            if (LibUsbAdapter.IsPresent())
            {
                RefreshPorts();
                PortCombo.SelectedItem = LibUsbAdapter.EntryName;
                Log($"USB でアダプタを検出しました。接続します。");
                Connect_Click(sender, e);
                return;
            }

            Log("全 COM ポートに状態要求を投げて RFCA を探します…");

            string? found = await Task.Run(() =>
                RfcaLink.FindAdapterPort(line => Dispatcher.UIThread.Post(() => Log(line))));

            RefreshPorts();

            if (found is null)
            {
                Log("RFCA の応答を返すポートが見つかりませんでした。");
                await Dialogs.Warn(this, "ポート自動検出", "RFCA が応答するシリアルポートが見つかりませんでした。\n\n" +
                    "・アダプタ背面 2 ポートのうち、吸い出し機側を PC に挿していますか\n" +
                    "  （もう一方は USB ハブです）\n" +
                    "・USB 延長ケーブルは通信対応のものですか\n" +
                    "  （充電専用ケーブルでは通信できません）");
                return;
            }

            PortCombo.SelectedItem = found;
            Log($"RFCA を {found} で検出しました。接続します。");
            Connect_Click(sender, e);
        }
        finally
        {
            AutoDetectPortButton.IsEnabled = _link is null;
            SetBusy(false);
        }
    }

    private async void Connect_Click(object? sender, RoutedEventArgs e)
    {
        if (_link is not null)
        {
            Disconnect();
            return;
        }

        if (PortCombo.SelectedItem is not string port)
        {
            await Dialogs.Warn(this, "RetroDumper", "COM ポートを選択してください。");
            return;
        }

        try
        {
            _link = CreateLink(port);
            _link.Trace = message => Dispatcher.UIThread.Post(() =>
            {
                if (VerboseTraceCheck.IsChecked == true) Log(message);
            });

            Log($"{port} に接続しました ({_link.PortSettings})。");
            ConnectButton.Content = "切断";
            SetConnectedState(true);
            DetectCartridge();
        }
        catch (Exception ex)
        {
            _link = null;
            Log($"接続に失敗しました: {ex.Message}");
            await Dialogs.Error(this, "RetroDumper", $"{port} を開けませんでした。\n\n{ex.Message}");
        }
    }

    private void Disconnect()
    {
        _cts?.Cancel();
        _link?.Dispose();
        _link = null;
        _info = null;

        ConnectButton.Content = "接続";
        CartKindText.Text = "—";
        CartKindText.Foreground = Brushes.Black;
        SetConnectedState(false);
        Log("切断しました。");
    }

    private void SetConnectedState(bool connected)
    {
        DetectButton.IsEnabled = connected;
        IdentifyButton.IsEnabled = connected;
        DiagnoseButton.IsEnabled = connected;
        SlotComparisonButton.IsEnabled = connected;
        NesWriteProbeButton.IsEnabled = connected;
        GbaHeadSampleButton.IsEnabled = connected;
        DumpButton.IsEnabled = connected && _info is not null;
    }

    // ==================================================================
    // 種別検出
    // ==================================================================

    private void Detect_Click(object? sender, RoutedEventArgs e) => DetectCartridge();

    private void DetectCartridge()
    {
        if (_link is null) return;

        try
        {
            _link.InvalidateWake();
            var status = _link.GetStatusWithRetry();

            CartKindText.Text = status.Describe();
            Log($"状態応答: {status} → {status.Describe()}");

            if (!status.HasResponse)
            {
                CartKindText.Foreground = Brushes.Crimson;
                Log("アダプタから応答がありません。次を確認してください:");
                Log("  1. COM ポートが正しいか（「ポート自動検出」を試してください）");
                Log("  2. アダプタ背面 2 ポートのうち、吸い出し機側を PC に挿しているか");
                Log("  3. USB 延長ケーブルが通信対応か（充電専用では通信できません）");
                return;
            }

            CartKindText.Foreground = status.Kind.IsConnected() ? Brushes.Green : Brushes.DarkOrange;

            if (!status.Kind.IsConnected())
            {
                Log("アダプタは応答していますが、カセットを検出していません。");
                Log("カセットの抜き差しと端子の清掃を試してください。");
                return;
            }

            if (AutoSelectCheck.IsChecked == true)
            {
                var dumper = DumperRegistry.ForKind(status.Kind);

                if (dumper is not null)
                {
                    DumperCombo.SelectedItem = dumper;
                    Log($"機種を自動選択: {dumper.Name}");
                }
                else
                {
                    Log($"種別 0x{(byte)status.Kind:X2} に対応する実装がありません。手動で選んでください。");
                }
            }

            UpdateReadiness();
        }
        catch (Exception ex)
        {
            Log($"種別取得に失敗しました: {ex.Message}");
        }
    }

    private void AutoSelect_Changed(object? sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;

        DumperCombo.IsEnabled = AutoSelectCheck.IsChecked != true;
        if (AutoSelectCheck.IsChecked == true) DetectCartridge();
    }

    private void UpdateReadiness()
    {
        if (DumperCombo?.SelectedItem is not ICartridgeDumper dumper)
        {
            if (ReadinessText is not null) ReadinessText.Text = "";
            return;
        }

        ReadinessText.Text = dumper.ReadinessDetail;
        ReadinessText.IsVisible = !string.IsNullOrEmpty(dumper.ReadinessDetail);
    }

    // ==================================================================
    // 識別・吸い出し
    // ==================================================================

    private async void Identify_Click(object? sender, RoutedEventArgs e)
    {
        if (_link is null) return;
        if (DumperCombo.SelectedItem is not ICartridgeDumper dumper) return;
        if (await BuildOptions() is not DumpOptions options) return;

        DetectCartridge();
        if (DumperCombo.SelectedItem is ICartridgeDumper refreshed) dumper = refreshed;

        // 別のカセットかもしれない。前のソフトの名前を持ち越さない。
        _identifiedName = null;
        _lastGbaRom = null;

        SetBusy(true);

        try
        {
            var link = _link;
            var info = await Task.Run(() => dumper.Identify(link, options));

            _info = info;
            _activeDumper = dumper;

            ShowCartridgeInfo(info);
            DumpButton.IsEnabled = true;
            Log($"識別完了: {info.Title} / {info.Mapper} / {FormatBytes(info.RomSize)}");
        }
        catch (Exception ex)
        {
            Log($"識別に失敗しました: {ex.Message}");
            await Dialogs.Warn(this, "識別失敗", ex.Message);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void ShowCartridgeInfo(CartridgeInfo info)
    {
        CartTitleText.Text = !string.IsNullOrWhiteSpace(info.Title)
            ? info.Title
            : info.Kind == CartridgeKind.Famicom
                // ファミコンのカセットはタイトルを持たない。読み出しの失敗ではない。
                ? "（ファミコンはタイトルを持ちません／吸い出し後に特定します）"
                : "(タイトルなし)";

        CartSummaryText.Text =
            $"{info.Mapper}    ROM {FormatBytes(info.RomSize)}" +
            (info.SaveSize > 0 ? $"    セーブ {FormatBytes(info.SaveSize)}" : "");

        _details.Clear();
        foreach (var detail in info.Details) _details.Add(new DetailRow(detail.Key, detail.Value));

        _warnings.Clear();
        foreach (string warning in info.Warnings) _warnings.Add(warning);
    }

    private async void Dump_Click(object? sender, RoutedEventArgs e)
    {
        if (_link is null || _info is null || _activeDumper is null) return;
        if (await BuildOptions() is not DumpOptions options) return;

        // 保存先は吸い出したあとに聞く。
        // ファミコンのカセットはタイトルを持たないため、吸い出して
        // No-Intro DAT と照合するまで正しい名前が分からない。
        _cts = new CancellationTokenSource();
        SetBusy(true);
        CancelButton.IsEnabled = true;

        var started = DateTime.Now;

        var progress = new Progress<DumpProgress>(p =>
        {
            DumpProgressBar.Value = p.Ratio;
            ProgressText.Text =
                $"{p.Stage}  {FormatBytes(p.BytesDone)} / {FormatBytes(p.BytesTotal)}  ({p.Ratio:P1})";
        });

        try
        {
            Log($"吸い出し開始: {_info.Title} ({FormatBytes(_info.RomSize)})");

            var link = _link;
            var dumper = _activeDumper;
            var info = _info;

            var result = await Task.Run(() =>
                dumper.Dump(link, info, options, progress, _cts.Token));

            Log($"CRC32: {result.Crc32:X8}");

            if (result.ChecksumOk is bool ok)
                Log($"チェックサム検証: {(ok ? "一致" : "不一致")} — {result.ChecksumDetail}");

            // GBA はセーブ装置の種類を ROM の中の目印から判定するので、
            // 読めたものを覚えておく。もう一度読ませずに済む。
            if (info.Kind == CartridgeKind.GameBoyAdvance) _lastGbaRom = result.Rom;

            // 照合してからファイル名を決める。
            var identified = ReportNoIntroMatch(result.Rom, result.Crc32);

            // セーブの保存名にも使う。
            _identifiedName = identified?.GameName;

            string suggested = identified is not null
                ? FileNaming.MakeRomFileName(identified.GameName, info.RomExtension)
                : MakeFileName(info);

            // ここが空になると保存ダイアログのファイル名欄が空で開く。
            // 経路が増えたので、値をログに残して追えるようにしておく。
            if (string.IsNullOrWhiteSpace(suggested))
            {
                Log($"警告: ファイル名を組み立てられませんでした" +
                    $"（タイトル「{info.Title}」拡張子「{info.RomExtension}」）。既定の名前を使います。");

                suggested = "cartridge" + (info.RomExtension is { Length: > 0 } ext ? ext : ".bin");
            }

            Log($"保存ダイアログの既定名: {suggested}");

            string extension = info.RomExtension.TrimStart('.');
            string? savePath;

            // 保存をやめると吸い出した内容は失われる。
            // 時間をかけて読んだものなので、取り違えでないことを一度確かめる。
            while ((savePath = await Dialogs.SaveFile(
                       this, "ROM の保存先", suggested, extension, "ROM ファイル")) is null)
            {
                bool discard = await Dialogs.Confirm(this, "保存の確認",
                    "保存をやめると、吸い出した内容は破棄されます。\n" +
                    "もう一度吸い出すには読み直しが必要です。\n\n" +
                    "破棄してよろしいですか？");

                if (discard)
                {
                    Log("保存を中止しました。吸い出した内容は破棄されます。");
                    ProgressText.Text = "保存せず終了";
                    return;
                }
            }

            await File.WriteAllBytesAsync(savePath, result.Rom);
            Log($"ROM を保存しました: {savePath} ({FormatBytes(result.Rom.LongLength)})");

            if (result.Save is { Length: > 0 })
            {
                string sramPath = Path.ChangeExtension(savePath, ".srm");
                await File.WriteAllBytesAsync(sramPath, result.Save);
                Log($"セーブデータを保存しました: {sramPath} ({FormatBytes(result.Save.LongLength)})");
            }

            ShowCartridgeInfo(result.Info);

            var elapsed = DateTime.Now - started;
            ProgressText.Text = $"完了 ({elapsed.TotalSeconds:0.0} 秒)";
            Log($"完了。所要時間 {elapsed.TotalSeconds:0.0} 秒 / " +
                $"平均 {result.Rom.LongLength / Math.Max(1.0, elapsed.TotalSeconds) / 1024.0:0.0} KB/s");

            if (result.ChecksumOk == false)
            {
                await Dialogs.Warn(this, "チェックサム不一致", $"吸い出しは完了しましたが、チェックサムが一致しません。\n\n{result.ChecksumDetail}");
            }
        }
        catch (OperationCanceledException)
        {
            Log("吸い出しを中止しました。");
            ProgressText.Text = "中止";
        }
        catch (RfcaWriteBlockedException)
        {
            Log("書き込みが保護で止められ、吸い出しを中止しました。");
            ProgressText.Text = "中止（書き込み保護）";
            await Dialogs.Warn(this, "書き込み保護",
                "カートリッジには何も書き込まずに中止しました。\n\n" +
                "バンク切り替えの書き込みが、許可されていない番地へ向かっています。\n" +
                "マッパーの判定が誤っている可能性があります。");
        }
        catch (Exception ex)
        {
            Log($"吸い出しに失敗しました: {ex.Message}");
            ProgressText.Text = "失敗";
            await Dialogs.Error(this, "吸い出し失敗", ex.Message);
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            CancelButton.IsEnabled = false;
            SetBusy(false);
        }
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e) => _cts?.Cancel();

    /// <summary>先頭が "NES" なら iNES ヘッダ付き。</summary>
    private static bool IsINesFile(byte[] rom)
        => rom.Length > 16
           && rom[0] == 'N' && rom[1] == 'E' && rom[2] == 'S' && rom[3] == 0x1A;

    /// <summary>
    /// 吸い出した ROM を No-Intro の DAT と照合する。
    ///
    /// DAT は同梱していない。利用者が DataBase フォルダに置いたものを読む。
    /// 無ければ何も言わずに黙っている（機能の必須要件ではない）。
    ///
    /// 一致すれば「正規のダンプと同一」と言い切れる。
    /// 一致しないこと自体は失敗を意味しない（未収録・リビジョン違い・
    /// 容量判定のずれなど理由はいろいろある）。
    /// </summary>
    private NoIntroEntry? ReportNoIntroMatch(byte[] rom, uint crc32)
    {
        var db = NoIntroDatabase.Load(log: null);

        if (db.IsEmpty)
        {
            Log("No-Intro DAT が読み込めませんでした。照合を省略します。");
            return null;
        }

        var match = db.Match(rom, rom.Length);

        if (match is not null)
        {
            Log($"No-Intro 一致: {match.GameName}");
            Log($"  {match.RomName} / {FormatBytes(match.Size)} / CRC32 {match.Crc32}");
            return match;
        }

        // ファミコンは iNES ヘッダ (16 バイト) を付けて出力している。
        // No-Intro には Headered と Headerless の 2 種類があり、
        // ヘッダのミラーリング指定などはカセットから読めず推測で埋めているため、
        // Headered とは PRG/CHR が正しくても一致しないことがある。
        // ROM 本体だけを Headerless の DAT と照合する。
        if (IsINesFile(rom))
        {
            var body = db.Match(rom.AsSpan(16), rom.Length - 16);

            if (body is not null)
            {
                Log($"No-Intro 一致 (Headerless): {body.GameName}");
                Log($"  {body.RomName} / {FormatBytes(body.Size)} / CRC32 {body.Crc32}");
                Log("  ROM 本体は正しく吸い出せています（iNES ヘッダは当アプリが付けたものです）。");
                return body;
            }
        }

        Log($"No-Intro 照合: 一致なし（CRC32 {crc32:X8} / {db.EntryCount} 件と比較）。");

        // 同じ CRC32 が無くても、容量だけ合う候補を挙げると原因の見当がつく。
        var sameCrc = db.FindByCrc(crc32);
        if (sameCrc.Count > 0)
            Log($"  CRC32 は一致しますが MD5/SHA-1 が違います: {sameCrc[0].GameName}");

        return null;
    }


    /// <summary>
    /// 入力欄の中身。
    ///
    /// Avalonia の TextBox.Text は string?（WPF は string）。
    /// 空とみなして受けるので、呼ぶ側で毎回 null を気にしなくてよい。
    /// </summary>
    private static string TextOf(TextBox box) => box.Text?.Trim() ?? "";

    private async Task<DumpOptions?> BuildOptions()
    {
        if (!int.TryParse(TextOf(ChunkSizeBox), out int chunk) || chunk <= 0)
        {
            await Dialogs.Warn(this, "設定", "転送サイズには正の整数を入れてください。");
            return null;
        }

        if (!int.TryParse(TextOf(RetryBox), out int retry) || retry < 0)
        {
            await Dialogs.Warn(this, "設定", "リトライ回数には 0 以上の整数を入れてください。");
            return null;
        }

        long? romSizeOverride = null;

        if (OverrideSizeCheck.IsChecked == true)
        {
            if (!double.TryParse(TextOf(RomSizeBox), out double amount) || amount <= 0)
            {
                await Dialogs.Warn(this, "設定", "ROM サイズには正の数を入れてください。");
                return null;
            }

            romSizeOverride = RomSizeUnitCombo.SelectedIndex switch
            {
                1 => (long)(amount * 1024),                 // KB
                2 => (long)(amount * 1024 * 1024 / 8),      // Mbit
                _ => (long)(amount * 1024 * 1024),          // MB
            };
        }

        return new DumpOptions
        {
            ChunkSize = chunk,
            RetryCount = retry,
            RomSizeOverride = romSizeOverride,
            SnesMapperOverride = MapperChoices[Math.Max(0, SnesMapperCombo.SelectedIndex)].Value,
            ForceMmcInit = ForceMmcCheck.IsChecked == true,
            // 確認できていない機種では、読んでも中身が当てにならない。
            // ROM の後ろに付けると、それがセーブだと思われてしまう。
            IncludeSaveRam = IncludeSaveCheck.IsChecked == true
                             && _info is not null
                             && SaveSupport.IsVerified(_info.Kind),
            VerifyChecksum = VerifyChecksumCheck.IsChecked == true,
            GbaRomBase = _gbaRomBase,
            NesMapperOverride = NesMapperChoices[Math.Max(0, NesMapperCombo.SelectedIndex)].Number,
            NesPrgSize = ParseKilobytes(TextOf(NesPrgSizeBox)),
            NesChrSize = ParseKilobytes(TextOf(NesChrSizeBox)),
        };
    }

    /// <summary>KB 表記の入力をバイト数に直す。空欄や不正なら null。</summary>
    private static long? ParseKilobytes(string text)
        => long.TryParse((text ?? "").Trim(), out long kb) && kb >= 0 ? kb * 1024 : null;

    private void OverrideSize_Changed(object? sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;

        bool on = OverrideSizeCheck.IsChecked == true;
        RomSizeBox.IsEnabled = on;
        RomSizeUnitCombo.IsEnabled = on;
    }

    // ==================================================================
    // 診断
    // ==================================================================

    private async void Diagnose_Click(object? sender, RoutedEventArgs e)
    {
        if (_link is null) return;

        SetBusy(true);

        try
        {
            Log("SFC 診断ダンプを開始します（読み出しのみ）…");

            var link = _link;

            // 結果は 1 行ずつ画面のログへ流れる。ファイルには落とさない。
            await Task.Run(() =>
                SnesDiagnostics.Run(link, line => Dispatcher.UIThread.Post(() => Log(line))));

            Log("診断が終わりました。結果は上のログに出ています。");

            await Dialogs.Info(this, "SFC 診断ダンプ", "診断が終わりました。\n\n結果はログ欄に出ています。");
        }
        catch (Exception ex)
        {
            Log($"診断に失敗しました: {ex.Message}");
            await Dialogs.Error(this, "診断失敗", ex.Message);
        }
        finally
        {
            SetBusy(false);
        }
    }

    /// <summary>
    /// 状態要求と判明済みリードを記録する。
    /// カートリッジを差し替えながら繰り返し押して、1 つのファイルで見比べる。
    /// </summary>
    /// <summary>
    /// マッパーへの書き込みが実際に届いているかを測る。
    ///
    /// ワルキューレの冒険で、PRG は正しく読めているのに、どの手順で
    /// バンクを切り替えても内容が変わらないことが分かった。アダプタは
    /// 受理応答を返すので、送れていないことがログからは見えない。
    /// 読み戻して比べるしか確かめようがない。
    /// </summary>
    private async void NesWriteProbe_Click(object? sender, RoutedEventArgs e)
    {
        if (_link is null) return;

        SetBusy(true);

        using var journal = ProbeJournal.InMemory(
            line => Dispatcher.UIThread.Post(() => Log(line)));

        try
        {
            _link.InvalidateWake();

            var link = _link;
            await Task.Run(() => NesWriteProbe.Run(link, journal));

            Log("書き込み検査が終わりました。結果は上のログに出ています。");
        }
        catch (RfcaDisconnectedException ex)
        {
            journal.Write($"！！ {ex.Message}");
            Log(ex.Message);
            await Dialogs.Error(this, "アダプタが切断されました", ex.Message);
            Disconnect();
        }
        catch (Exception ex)
        {
            journal.Write($"！！ {ex.GetType().Name}: {ex.Message}");
            Log($"検査に失敗しました: {ex.Message}");
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void SlotComparison_Click(object? sender, RoutedEventArgs e)
    {
        if (_link is null) return;

        string label = string.IsNullOrWhiteSpace(SlotLabelBox.Text)
            ? "（名称未設定）"
            : SlotLabelBox.Text.Trim();

        SetBusy(true);

        using var journal = ProbeJournal.InMemory(
            line => Dispatcher.UIThread.Post(() => Log(line)));

        try
        {
            _link.InvalidateWake();

            var link = _link;
            await Task.Run(() => SlotComparison.Run(link, label, journal));

            Log($"「{label}」の測定が終わりました。結果は上のログに出ています。");
        }
        catch (RfcaDisconnectedException ex)
        {
            journal.Write($"！！ {ex.Message}");
            Log(ex.Message);
            await Dialogs.Error(this, "アダプタが切断されました", ex.Message);
            Disconnect();
        }
        catch (Exception ex)
        {
            journal.Write($"！！ {ex.GetType().Name}: {ex.Message}");
            Log($"記録に失敗しました: {ex.Message}");
        }
        finally
        {
            SetBusy(false);
        }
    }

    /// <summary>
    /// GBA スロットの先頭 4KB を採取し、任天堂ロゴの位置から
    /// ROM 先頭がどのアドレスに対応するのかを確かめる。
    /// </summary>
    private async void GbaHeadSample_Click(object? sender, RoutedEventArgs e)
    {
        if (_link is null) return;

        _cts = new CancellationTokenSource();
        SetBusy(true);
        ProbeCancelButton.IsEnabled = true;

        using var journal = ProbeJournal.InMemory(
            line => Dispatcher.UIThread.Post(() => Log(line)));

        try
        {
            Log("GBA 先頭の採取を開始します。結果はログに出ます。");
            _link.InvalidateWake();

            var link = _link;
            var token = _cts.Token;
            var result = await Task.Run(() => GbaHeadSampler.Run(link, journal, 0x1000, token));

            // 採取した中身は自動では書き出さない。
            // 現物が要るのは読み違いを追うときだけなので、そのときに尋ねる。
            await OfferSaveSampleAsync(result.Data);

            if (result.LogoAt >= 0)
            {
                _gbaRomBase = result.RomBase;

                AssignedText.Text =
                    $"任天堂ロゴ 0x{result.LogoAt:X4} / ROM 先頭 0x{result.RomBase:X4}";

                await Dialogs.Info(this, "GBA 先頭の採取", "任天堂ロゴを検出しました。\n\n" +
                    $"ロゴの位置 : 0x{result.LogoAt:X4}\n" +
                    $"ROM 先頭   : アドレス 0x{result.RomBase:X4}");
            }
            else
            {
                AssignedText.Text = "任天堂ロゴを検出できませんでした。";

                await Dialogs.Warn(this, "GBA 先頭の採取", "任天堂ロゴが見つかりませんでした。\n\n" +
                    "カートリッジを挿し直してから、もう一度試してください。");
            }
        }
        catch (OperationCanceledException)
        {
            journal.Write("（利用者が中止しました）");
            Log("採取を中止しました。");
        }
        catch (RfcaDisconnectedException ex)
        {
            journal.Write($"！！ {ex.Message}");
            Log(ex.Message);
            await Dialogs.Error(this, "アダプタが切断されました", ex.Message);
            Disconnect();
        }
        catch (Exception ex)
        {
            journal.Write($"！！ {ex.GetType().Name}: {ex.Message}");
            Log($"採取に失敗しました: {ex.Message}");
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            ProbeCancelButton.IsEnabled = false;
            SetBusy(false);
        }
    }

    // ==================================================================
    // 共通
    // ==================================================================

    /// <summary>吸い出し済みの GBA の ROM。セーブ装置の判定に使う。</summary>
    private byte[]? _lastGbaRom;

    /// <summary>
    /// No-Intro で特定したソフト名。セーブの保存名に使う。
    ///
    /// カートリッジのヘッダにある名前は短く詰められていて
    /// （"POKEMON EMER"）、あとから見て分かりにくい。
    /// ROM を読んだついでに照合できているなら、そちらの名前を使う。
    /// カセットを入れ替えたら捨てる。別のソフトの名前で保存しては困る。
    /// </summary>
    private string? _identifiedName;

    /// <summary>
    /// EEPROM の容量を根拠をもって決められたか。
    ///
    /// 中身が空のカセットでは読んでも分からない。その場合に限り、
    /// 書き込むファイルの大きさを手掛かりとして採用してよい。
    /// </summary>
    private bool _eepromSizeCertain = true;

    /// <summary>「自動」に続けて、種類を手で選べるようにしておく。</summary>
    private static readonly GbaSaveType[] GbaSaveTypeOrder =
    [
        GbaSaveType.None,           // 0 番は「自動」
        GbaSaveType.Sram, GbaSaveType.Fram,
        GbaSaveType.Eeprom4k, GbaSaveType.Eeprom64k,
        GbaSaveType.Flash512k, GbaSaveType.Flash1M,
    ];

    private void InitializeGbaSaveTypes()
    {
        GbaSaveTypeCombo.Items.Add("自動（ROM の目印から判定）");

        foreach (var type in GbaSaveTypeOrder[1..])
            GbaSaveTypeCombo.Items.Add(GbaSave.DisplayName(type));

        GbaSaveTypeCombo.SelectedIndex = 0;
    }

    private void GbaSaveWriteAllow_Changed(object? sender, RoutedEventArgs e)
    {
        bool allow = GbaSaveWriteAllowCheck.IsChecked == true;

        if (_link is not null) _link.AllowSaveWrites = allow;

        bool saveOk = _link is not null && _info is not null && SaveSupport.IsVerified(_info.Kind);

        GbaSaveWriteButton.IsEnabled = allow && saveOk;
        SaveEraseButton.IsEnabled = allow && saveOk;

        Log(allow
            ? "セーブデータの書き込みを許可しました。ROM 領域には書き込めません。"
            : "セーブデータの書き込みを禁止しました。");
    }

    /// <summary>
    /// セーブ装置の種類を決める。
    ///
    /// 「自動」のときは ROM の中の目印を探す。GBA は種類をヘッダで申告しないため、
    /// これ以外に知る方法がない。吸い出し済みの ROM があればそれを使い、
    /// 無ければ読んでから判定する。
    /// </summary>
    private async Task<GbaSaveType> ResolveGbaSaveTypeAsync()
    {
        int index = GbaSaveTypeCombo.SelectedIndex;

        if (index > 0) return GbaSaveTypeOrder[index];

        if (_lastGbaRom is null)
        {
            if (_link is null || _info is null || _activeDumper is null)
            {
                Log("先に「カセットを識別」を押してください。");
                return GbaSaveType.None;
            }

            Log("セーブ装置を判定するため、先に ROM を読みます。");

            var link = _link;
            var info = _info;
            var dumper = _activeDumper;
            var options = await BuildOptions() ?? new DumpOptions();
            var token = _cts?.Token ?? CancellationToken.None;

            var romProgress = new Progress<DumpProgress>(p =>
            {
                DumpProgressBar.Value = p.Ratio;
                ProgressText.Text = $"{p.Stage}  {p.Ratio:P1}";
            });

            var result = await Task.Run(() => dumper.Dump(link, info, options, romProgress, token));

            _lastGbaRom = result.Rom;
        }

        // ROM を読んだのだから、ついでに名前も引いておく。
        // セーブの保存名に使う。読み直す必要はない。
        _identifiedName ??= ReportNoIntroMatch(_lastGbaRom, Checksums.Crc32(_lastGbaRom))?.GameName;

        var detected = GbaSave.Detect(_lastGbaRom);

        if (detected == GbaSaveType.None)
        {
            Log("ROM に目印が見つかりませんでした。セーブしないソフトか、独自の方式です。手で指定してください。");
            return detected;
        }

        // EEPROM の目印は 4kbit も 64kbit も同じで、容量が書かれていない。
        // 読んだ内容から判定する。読むだけで書き込みはしない。
        if (GbaSave.AlternateEeprom(detected) is not null && _link is not null)
        {
            var link = _link;
            var token = _cts?.Token ?? CancellationToken.None;

            var probe = await Task.Run(() => GbaSave.ProbeEepromSize(link, detected, token));

            _eepromSizeCertain = probe.Determined;
            detected = probe.Type;

            if (probe.Reason.Length > 0)
                Log(probe.Determined
                    ? $"EEPROM の容量を判定しました: {probe.Reason}"
                    : $"EEPROM の容量を決められませんでした: {probe.Reason}");
        }
        else
        {
            _eepromSizeCertain = true;
        }

        Log($"セーブ装置を判定しました: {GbaSave.DisplayName(detected)}");

        return detected;
    }

    /// <summary>読み書きする対象。機種ごとの違いをここで吸収する。</summary>
    private sealed record SaveTarget(string Label, long Size, GbaSaveType GbaType);

    /// <summary>
    /// 何をどれだけ読み書きするかを決める。
    ///
    /// GBA だけはセーブ装置の種類をヘッダで申告しないため、
    /// ROM の中の目印から判定する。他の機種はヘッダから分かる。
    /// </summary>
    private async Task<SaveTarget?> ResolveSaveTargetAsync()
    {
        if (_info is null)
        {
            Log("先に「カセットを識別」を押してください。");
            return null;
        }

        // **実機で確かめた機種だけを通す。**
        // 未検証というだけでなく、SFC はセーブ RAM の窓でバスが浮いており
        // 読み戻しの照合そのものが当てにならない。安全網が外れた状態で
        // 「書けました」と言うより、出さないほうがよい。
        if (!SaveSupport.IsVerified(_info.Kind))
        {
            Log(SaveSupport.ReasonNotVerified(_info.Kind));
            return null;
        }

        switch (_info.Kind)
        {
            case CartridgeKind.GameBoyAdvance:
            {
                var type = await ResolveGbaSaveTypeAsync();
                if (type == GbaSaveType.None) return null;

                return new SaveTarget(GbaSave.DisplayName(type), GbaSave.SizeOf(type), type);
            }

            case CartridgeKind.SuperFamicom:
            {
                await EnsureIdentifiedNameAsync();

                if (_info.SnesMapping is null)
                {
                    Log("SFC のマッパーが分かりません。セーブを読み書きできません。");
                    return null;
                }

                if (_info.SaveMemorySize <= 0)
                {
                    Log("このカートリッジにはセーブ RAM がありません。");
                    return null;
                }

                return new SaveTarget(
                    $"SFC セーブ RAM {_info.SaveMemorySize / 1024}KB",
                    _info.SaveMemorySize, GbaSaveType.None);
            }

            case CartridgeKind.GameBoy:
            {
                await EnsureIdentifiedNameAsync();

                if (_info.GbCartridgeType is null)
                {
                    Log("GB のカートリッジ種別が分かりません。セーブを読み書きできません。");
                    return null;
                }

                if (_info.SaveMemorySize <= 0)
                {
                    Log("このカートリッジにはセーブ用の外部 RAM がありません。");
                    return null;
                }

                return new SaveTarget(
                    $"GB セーブ {_info.SaveMemorySize / 1024}KB ({_info.Mapper})",
                    _info.SaveMemorySize, GbaSaveType.None);
            }

            case CartridgeKind.MarkIIIOrGameGear:
            {
                await EnsureIdentifiedNameAsync();

                // 容量は申告されない。読んだ内容から決まるので、ここでは上限を渡す。
                return new SaveTarget("マークIII / ゲームギア セーブ", SmsSave.MaxSize, GbaSaveType.None);
            }

            default:
                Log($"{_info.Kind.ToDisplayName()} のセーブ読み書きには対応していません。");
                return null;
        }
    }

    private byte[] ReadSaveCore(
        IRfcaLink link, CartridgeInfo info, SaveTarget target,
        IProgress<DumpProgress>? progress, CancellationToken token)
        => info.Kind switch
        {
            CartridgeKind.GameBoyAdvance =>
                GbaSave.Read(link, target.GbaType, progress, token),

            CartridgeKind.SuperFamicom =>
                SnesSave.Read(link, info.SnesMapping!.Value, target.Size, progress, token),

            CartridgeKind.GameBoy =>
                GbSave.Read(link, info.GbCartridgeType!.Value, target.Size, progress, token),

            CartridgeKind.MarkIIIOrGameGear => SmsSave.Read(link, progress, token),

            _ => throw new RfcaException("この機種のセーブ読み出しには対応していません。"),
        };

    private void WriteSaveCore(
        IRfcaLink link, CartridgeInfo info, SaveTarget target, byte[] data,
        IProgress<DumpProgress>? progress, CancellationToken token)
    {
        switch (info.Kind)
        {
            case CartridgeKind.GameBoyAdvance:
                GbaSave.Write(link, target.GbaType, data, progress, token);
                break;

            case CartridgeKind.SuperFamicom:
                SnesSave.Write(link, info.SnesMapping!.Value, data, progress, token);
                break;

            case CartridgeKind.GameBoy:
                GbSave.Write(link, info.GbCartridgeType!.Value, data, progress, token);
                break;

            case CartridgeKind.MarkIIIOrGameGear:
                SmsSave.Write(link, data, progress, token);
                break;

            default:
                throw new RfcaException("この機種のセーブ書き込みには対応していません。");
        }
    }

    /// <summary>
    /// セーブの保存名に使う名前を、まだ持っていなければ ROM を読んで引く。
    ///
    /// GBA はセーブ装置の判定で ROM を読むので、そのついでに照合できる。
    /// SFC と GB は読む理由が無いため、名前のためだけに読むことになる。
    /// それでもヘッダの短いタイトルより、No-Intro の名前で残したほうが
    /// あとから何のセーブか分かる。
    ///
    /// 引けなくても止めない。ヘッダのタイトルで保存すればよい。
    /// </summary>
    private async Task EnsureIdentifiedNameAsync()
    {
        if (_identifiedName is not null) return;
        if (_link is null || _info is null || _activeDumper is null) return;

        var link = _link;
        var info = _info;
        var dumper = _activeDumper;
        var options = await BuildOptions() ?? new DumpOptions();
        var token = _cts?.Token ?? CancellationToken.None;

        Log("セーブの名前を決めるため、ROM を読んで No-Intro と照合します。");

        var romProgress = new Progress<DumpProgress>(p =>
        {
            DumpProgressBar.Value = p.Ratio;
            ProgressText.Text = $"{p.Stage}  {p.Ratio:P1}";
        });

        try
        {
            var result = await Task.Run(() => dumper.Dump(link, info, options, romProgress, token));

            _identifiedName = ReportNoIntroMatch(result.Rom, result.Crc32)?.GameName;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 名前が付かないだけ。セーブの読み書きは続けられる。
            Log($"ROM の照合に失敗しました（ヘッダのタイトルで保存します）: {ex.Message}");
        }
    }

    private async void GbaSaveRead_Click(object? sender, RoutedEventArgs e)
    {
        if (_link is null) return;

        _cts = new CancellationTokenSource();
        SetBusy(true);
        CancelButton.IsEnabled = true;

        try
        {
            var target = await ResolveSaveTargetAsync();
            if (target is null || _info is null) return;

            var progress = new Progress<DumpProgress>(p =>
            {
                DumpProgressBar.Value = p.Ratio;
                ProgressText.Text = $"{p.Stage}  {FormatBytes(p.BytesDone)} / {FormatBytes(p.BytesTotal)}";
            });

            var link = _link;
            var info = _info;
            var token = _cts.Token;

            Log($"セーブを吸い出します: {target.Label}");

            byte[] save = await Task.Run(() => ReadSaveCore(link, info, target, progress, token));

            // ヘッダの名前ではなく、No-Intro で特定した名前を使う。
            // "POKEMON EMER" より "Pocket Monsters - Emerald (Japan)" のほうが、
            // あとからファイルを見たときに何のセーブか分かる。
            string? saveName = _identifiedName ?? _info?.Title;

            string? savePath = await Dialogs.SaveFile(
                this, "セーブデータの保存先",
                FileNaming.MakeRomFileName(saveName, ".sav"), "sav", "セーブデータ");

            if (savePath is null)
            {
                Log("保存を中止しました。");
                return;
            }

            await File.WriteAllBytesAsync(savePath, save);

            Log($"セーブを保存しました: {savePath} ({FormatBytes(save.Length)})");
            ProgressText.Text = "セーブの吸い出し完了";
        }
        catch (OperationCanceledException)
        {
            Log("セーブの吸い出しを中止しました。");
        }
        catch (Exception ex)
        {
            Log($"セーブの吸い出しに失敗しました: {ex.Message}");
            await Dialogs.Error(this, "セーブの吸い出し", ex.Message);
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            CancelButton.IsEnabled = false;
            SetBusy(false);
        }
    }

    private async void GbaSaveWrite_Click(object? sender, RoutedEventArgs e)
    {
        if (_link is null) return;

        if (GbaSaveWriteAllowCheck.IsChecked != true)
        {
            Log("セーブデータの書き込みが許可されていません。");
            return;
        }

        _cts = new CancellationTokenSource();
        SetBusy(true);
        CancelButton.IsEnabled = true;

        try
        {
            var target = await ResolveSaveTargetAsync();
            if (target is null || _info is null) return;

            long size = target.Size;


            string? openPath = await Dialogs.OpenFile(
                this, "書き込むセーブデータ", "sav", "セーブデータ");

            if (openPath is null)
            {
                Log("書き込みを中止しました。");
                return;
            }

            byte[] data = await File.ReadAllBytesAsync(openPath);

            // EEPROM は目印で容量が決まらない。選ばれたファイルが
            // もう一方の容量に一致するなら、取り違えではなく容量の判定違いの
            // 可能性が高い。捨てずに、そちらとして書くかを尋ねる。
            //
            // **読み替えは必須。**EEPROM は容量で通信のアドレス幅が変わるため、
            // 型と大きさが食い違ったまま書くと、書きと読み戻しが噛み合わない。
            if (data.Length != size
                && _info.Kind == CartridgeKind.GameBoyAdvance
                && GbaSave.AlternateEeprom(target.GbaType) is GbaSaveType alternate
                && data.Length == GbaSave.SizeOf(alternate))
            {
                // 容量を決められていないなら、ファイルの大きさが唯一の手掛かり。
                // 根拠が無いほうを保って尋ねるより、そのまま採用するほうが素直。
                bool accept = !_eepromSizeCertain;

                if (accept)
                {
                    Log($"EEPROM の容量を読み分けられなかったため、" +
                        $"選ばれたファイルに合わせて {GbaSave.DisplayName(alternate)} として扱います。");
                }
                else
                {
                    bool switchTo = await Dialogs.Confirm(this, "セーブの書き込み",
                        $"選んだファイルは {data.Length} バイトで、" +
                        $"{GbaSave.DisplayName(alternate)} の大きさに一致します。\n\n" +
                        $"ただし読み出した内容からは {target.Label} と判断しています。\n" +
                        $"別のカセットのセーブを選んでいないか確かめてください。\n\n" +
                        $"{GbaSave.DisplayName(alternate)} として書き込みますか？");

                    accept = switchTo;
                }

                if (accept)
                {
                    target = target with
                    {
                        Label = GbaSave.DisplayName(alternate),
                        Size = GbaSave.SizeOf(alternate),
                        GbaType = alternate,
                    };

                    size = target.Size;

                    Log($"セーブ装置を {target.Label} として扱います。");
                }
            }

            if (data.Length > size)
            {
                string message =
                    $"ファイルが {target.Label} より大きく、収まりません。\n\n" +
                    $"装置: {size} バイト\n選んだファイル: {data.Length} バイト";

                Log(message.Replace("\n", " "));
                await Dialogs.Warn(this, "セーブの書き込み", message);
                return;
            }

            // 装置より小さいファイルは、その分だけ書く。残りは触らない。
            // 参照実装も短いファイルを拒まない。
            string shortNote = data.Length < size
                ? $"書き込むのは先頭 {data.Length} バイトで、" +
                  $"残りの {size - data.Length} バイトはそのまま残ります。\n\n"
                : "";

            if (shortNote.Length > 0)
                Log($"ファイルは {data.Length} バイトで、装置の {size} バイトより小さいため、" +
                    "その分だけ書き込みます。残りはそのまま残ります。");

            var link = _link;
            var info = _info;
            var token = _cts.Token;

            // 上書きする前に、今カートリッジに入っているものを読んでおく。
            // 取り違えて書いたとき、元に戻せる手立てがこれしかない。
            //
            // **控えはメモリにだけ持ち、ファイルは作らない。**
            // 失敗したときはその場で書き戻す。
            // 画面を閉じてしまうと控えも消えるので、戻すならその場で。
            Log("上書きする前に、現在のセーブを控えます。");

            byte[] backup = await Task.Run(() => ReadSaveCore(link, info, target, null, token));

            Log($"現在のセーブ {backup.Length} バイトを控えました。" +
                "書き込みに失敗したら、その場で書き戻せます。");

            bool confirm = await Dialogs.Confirm(this, "セーブの書き込み",
                "カートリッジのセーブデータを上書きします。\n\n" +
                $"対象: {target.Label}\n" +
                $"書き込むファイル: {Path.GetFileName(openPath)}\n" +
                $"大きさ: {data.Length} バイト\n\n" +
                shortNote +
                "現在のセーブは控えてあります。" +
                "失敗したときは、その場で書き戻せます。\n\n" +
                "書き込みを実行しますか？");

            if (!confirm)
            {
                Log("書き込みを中止しました。");
                return;
            }

            var progress = new Progress<DumpProgress>(p =>
            {
                DumpProgressBar.Value = p.Ratio;
                ProgressText.Text = $"{p.Stage}  {FormatBytes(p.BytesDone)} / {FormatBytes(p.BytesTotal)}";
            });

            try
            {
                await Task.Run(() => WriteSaveCore(link, info, target, data, progress, token));
            }
            catch (RfcaException ex)
            {
                // 照合に失敗した時点で、カートリッジのセーブは中途半端になっている。
                // 控えは取ってあるので、その場で戻せるようにする。
                // 画面を閉じてから気付くのでは遅い。
                Log($"セーブの書き込みに失敗しました: {ex.Message}");

                await OfferRestoreAsync(link, info, target, backup, progress, token);
                return;
            }

            Log("セーブを書き込み、読み戻して一致を確認しました。");
            ProgressText.Text = "セーブの書き込み完了";
        }
        catch (OperationCanceledException)
        {
            Log("セーブの書き込みを中止しました。");
        }
        catch (Exception ex)
        {
            Log($"セーブの書き込みに失敗しました: {ex.Message}");
            await Dialogs.Error(this, "セーブの書き込み", ex.Message);
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            CancelButton.IsEnabled = false;
            SetBusy(false);
        }
    }

    /// <summary>
    /// 書き込みに失敗したとき、控えを書き戻して元の状態に戻す。
    ///
    /// 照合に失敗した時点で、カートリッジのセーブは中途半端になっている。
    /// 画面を閉じてから気付くのでは遅いので、その場で戻せる道を用意しておく。
    ///
    /// **控えはメモリにしかない。**ここで戻さずに画面を閉じると、
    /// 書き込む前の状態には戻せなくなる。
    /// </summary>
    private async Task OfferRestoreAsync(
        IRfcaLink link, CartridgeInfo info, SaveTarget target,
        byte[] backup,
        IProgress<DumpProgress> progress, CancellationToken token)
    {
        bool answer = await Dialogs.Confirm(this, "セーブの書き込み",
            "書き込みに失敗しました。\n" +
            "カートリッジのセーブは中途半端な状態になっている可能性があります。\n\n" +
            "書き込む前の控えを書き戻して、元の状態に戻しますか？\n\n" +
            $"大きさ: {backup.Length} バイト\n\n" +
            "控えはこの画面の中にしかありません。" +
            "ここで戻さないと、元の状態には戻せなくなります。",
            DialogKind.Error);

        if (!answer)
        {
            Log("控えを書き戻しませんでした。" +
                "書き込む前の状態に戻す手立てはもうありません。");

            ProgressText.Text = "書き込み失敗（元に戻していません）";
            return;
        }

        try
        {
            Log("控えを書き戻します。");

            await Task.Run(() => WriteSaveCore(link, info, target, backup, progress, token));

            Log("控えを書き戻し、元の状態に戻しました。");
            ProgressText.Text = "元の状態に戻しました";
        }
        catch (Exception ex)
        {
            Log($"控えの書き戻しにも失敗しました: {ex.Message}");

            await Dialogs.Error(this, "セーブの書き込み", "控えの書き戻しにも失敗しました。\n\n" +
                "カートリッジを挿し直してから、もう一度書き込んでください。");

            ProgressText.Text = "書き込み失敗（元に戻せていません）";
        }
    }

    /// <summary>
    /// カートリッジのセーブを全面同じ値で埋める。
    ///
    /// 埋める値は利用者が選ぶ。既定は 0xFF。
    /// フラッシュと EEPROM は 0xFF が消去済みの状態そのもので、
    /// 0x00 を書くのは全ビットを焼くことになり消去の逆になる。
    /// SRAM・FRAM には消去状態が無いので、どちらでも等価。
    ///
    /// **消す大きさは、申告値ではなく読み戻せた長さに合わせる。**
    /// マークIII / ゲームギアは容量を申告しないので、
    /// 読んで初めて 8KB / 16KB / 32KB のどれかが分かる。
    /// 上限の 32KB を書きにいくと、載っていない領域へ回り込んで
    /// 折り返した先を潰しかねない。
    /// </summary>
    private async void SaveErase_Click(object? sender, RoutedEventArgs e)
    {
        if (_link is null) return;

        if (GbaSaveWriteAllowCheck.IsChecked != true)
        {
            Log("セーブデータの書き込みが許可されていません。");
            return;
        }

        _cts = new CancellationTokenSource();
        SetBusy(true);
        CancelButton.IsEnabled = true;

        try
        {
            var target = await ResolveSaveTargetAsync();
            if (target is null || _info is null) return;

            byte filler = SaveEraseValueCombo.SelectedIndex == 1 ? (byte)0x00 : (byte)0xFF;

            var link = _link;
            var info = _info;
            var token = _cts.Token;

            // 消す前に、今入っているものを読む。
            // 控えであると同時に、消す大きさもここで決まる。
            Log("消去する前に、現在のセーブを控えます。");

            byte[] backup = await Task.Run(() => ReadSaveCore(link, info, target, null, token));

            if (backup.Length == 0)
            {
                Log("セーブを読み出せませんでした。消去は行いません。");
                return;
            }

            // 控えはメモリにだけ持つ。ファイルは作らない。
            Log($"現在のセーブ {backup.Length} バイトを控えました。");

            bool confirm = await Dialogs.Confirm(this, "セーブの消去",
                "カートリッジのセーブを消去します。\n\n" +
                $"対象: {target.Label}\n" +
                $"消す大きさ: {backup.Length} バイト\n" +
                $"埋める値: 0x{filler:X2}\n\n" +
                "消したセーブは戻せません。\n" +
                "残しておきたいなら、先に「セーブを吸い出す」で保存してください。\n\n" +
                "消去しますか？");

            if (!confirm)
            {
                Log("消去を中止しました。");
                return;
            }

            var progress = new Progress<DumpProgress>(p =>
            {
                DumpProgressBar.Value = p.Ratio;
                ProgressText.Text = $"{p.Stage}  {FormatBytes(p.BytesDone)} / {FormatBytes(p.BytesTotal)}";
            });

            var blank = new byte[backup.Length];
            Array.Fill(blank, filler);

            try
            {
                await Task.Run(() => WriteSaveCore(link, info, target, blank, progress, token));
            }
            catch (RfcaException ex)
            {
                // 途中で止まると、セーブは消えかけの状態になっている。
                // 書き込みと同じく、その場で控えを書き戻せるようにする。
                Log($"セーブの消去に失敗しました: {ex.Message}");

                await OfferRestoreAsync(link, info, target, backup, progress, token);
                return;
            }

            Log($"セーブを 0x{filler:X2} で消去し、読み戻して確認しました。");
            ProgressText.Text = "セーブの消去完了";
        }
        catch (OperationCanceledException)
        {
            Log("セーブの消去を中止しました。");
        }
        catch (Exception ex)
        {
            Log($"セーブの消去に失敗しました: {ex.Message}");
            await Dialogs.Error(this, "セーブの消去", ex.Message);
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            CancelButton.IsEnabled = false;
            SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        bool live = !busy && _link is not null;

        IdentifyButton.IsEnabled = live;
        DumpButton.IsEnabled = live && _info is not null;
        ConnectButton.IsEnabled = !busy;
        DetectButton.IsEnabled = live;
        DiagnoseButton.IsEnabled = live;
        SlotComparisonButton.IsEnabled = live;
        NesWriteProbeButton.IsEnabled = live;
        GbaHeadSampleButton.IsEnabled = live;
        // 実機で確かめた機種以外では押せないようにする。
        // 押してから「対応していません」と言われるより分かりやすい。
        bool saveOk = live && _info is not null && SaveSupport.IsVerified(_info.Kind);

        GbaSaveReadButton.IsEnabled = saveOk;
        GbaSaveWriteAllowCheck.IsEnabled = saveOk;
        GbaSaveWriteButton.IsEnabled = saveOk && GbaSaveWriteAllowCheck.IsChecked == true;
        SaveEraseButton.IsEnabled = saveOk && GbaSaveWriteAllowCheck.IsChecked == true;
        SaveEraseValueCombo.IsEnabled = saveOk;
        AutoDetectPortButton.IsEnabled = !busy && _link is null;

        Cursor = new Cursor(busy ? StandardCursorType.Wait : StandardCursorType.Arrow);
    }

    /// <summary>
    /// 採取した中身を残すかを尋ねる。断られたら何もしない。
    ///
    /// 読み違いを追うには現物が要るが、要るのは失敗したときだけ。
    /// 毎回ファイルを置くほどのものではないので、その場で尋ねる。
    /// </summary>
    private async Task OfferSaveSampleAsync(byte[] data)
    {
        bool answer = await Dialogs.Confirm(this, "GBA 先頭の採取",
            $"採取した {FormatBytes(data.Length)} を保存しますか？\n\n" +
            "読み違いを調べるときに使います。不要なら「いいえ」で構いません。",
            DialogKind.Info);

        if (!answer) return;

        string? savePath = await Dialogs.SaveFile(
            this, "採取した内容の保存先",
            $"gba-head-{DateTime.Now:yyyyMMdd-HHmmss}.bin", "bin", "バイナリ");

        if (savePath is null) return;

        try
        {
            await File.WriteAllBytesAsync(savePath, data);
            Log($"採取データを保存しました: {savePath}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log($"採取データを保存できませんでした: {ex.Message}");
        }
    }

    /// <summary>
    /// 組み込まれた版。ウィンドウのタイトルに出す。
    ///
    /// 実機で試しては直す往復が続くため、
    /// 今動かしているのがどのビルドかを取り違えないようにする。
    /// </summary>
    private static string AppVersion
    {
        get
        {
            var version = System.Reflection.Assembly
                .GetExecutingAssembly()
                .GetName()
                .Version;

            return version is null
                ? ""
                : $"v{version.Major}.{version.Minor}.{version.Build}";
        }
    }

    private static string MakeFileName(CartridgeInfo info)
        => FileNaming.MakeRomFileName(info.Title, info.RomExtension);

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.#} KB";
        return $"{bytes / 1024.0 / 1024.0:0.##} MB";
    }

    /// <summary>
    /// ログ欄へ 1 行足す。
    ///
    /// WPF の TextBox には AppendText があるが Avalonia には無い。
    /// 末尾へ足してから、見えている位置も末尾へ送る。
    /// </summary>
    private void AppendLog(string text)
    {
        LogBox.Text += text;
        LogBox.CaretIndex = LogBox.Text?.Length ?? 0;
    }

    private void Log(string message)
    {
        AppendLog($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
    }

    private void ClearLog_Click(object? sender, RoutedEventArgs e) => LogBox.Clear();

    protected override void OnClosed(EventArgs e)
    {
        _cts?.Cancel();
        _link?.Dispose();
        base.OnClosed(e);
    }
}
