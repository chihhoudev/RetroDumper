using RetroDumper.Core.Transport;

namespace RetroDumper.Libusb;

/// <summary>
/// libusb-1.0 経由で RFCA と話すためのバイト列の通り道。
///
/// アダプタは CDC-ACM のクラスコードを名乗るが CDC functional descriptor
/// (Header / Call Management / ACM / Union) が 1 つも入っていないため、
/// Linux では ACM ドライバが結合せずシリアルポートが生えない。
/// また Linux では環境によって cdc_acm が結合する場合としない場合があるが、
/// libusb の自動カーネルドライバ切り離し＋バルク転送により同じ経路で通信できる。
///
/// 実測で確かめた仕様:
///   interface 0 = CDC 制御 (class 2/2/1)、EP 0x83 Interrupt IN 8B
///   interface 1 = CDC データ (class 10)、EP 0x81 Bulk IN 64B / 0x02 Bulk OUT 64B
/// </summary>
public sealed unsafe class LibUsbRfcaChannel : IRfcaByteChannel
{
    /// <summary>アダプタの USB ID。実測値。</summary>
    public const int VendorId = 0xF00D;
    public const int ProductId = 0x1337;

    /// <summary>既存のシリアル実装と同じ 115200 8N1。</summary>
    public const uint BaudRate = 115200;

    /// <summary>DTR/RTS を立ててから話し始めるまでの待ち時間。シリアル版と同じ。</summary>
    public const int SettleMilliseconds = 300;

    private IntPtr _ctx;
    private IntPtr _handle;
    private int _controlInterface = -1;
    private int _dataInterface = -1;
    private bool _controlClaimed;
    private bool _dataClaimed;
    private byte _epIn;
    private byte _epOut;
    private ushort _maxPacketIn = 64;
    private ushort _maxPacketOut = 64;
    private bool _disposed;

    public Action<string>? Trace { get; set; }

    public static bool IsPresent()
    {
        IntPtr ctx = IntPtr.Zero;
        IntPtr* list = null;
        try
        {
            if (LibUsb.Init(out ctx) != LibUsb.Success || ctx == IntPtr.Zero)
                return false;

            nint count = LibUsb.GetDeviceList(ctx, out list);
            if (count < 0 || list is null)
                return false;

            for (nint i = 0; i < count; i++)
            {
                if (LibUsb.GetDeviceDescriptor(list[i], out var desc) == LibUsb.Success &&
                    desc.idVendor == VendorId &&
                    desc.idProduct == ProductId)
                {
                    return true;
                }
            }

            return false;
        }
        catch (DllNotFoundException)
        {
            return false;
        }
        finally
        {
            if (list is not null)
                LibUsb.FreeDeviceList(list, 1);
            if (ctx != IntPtr.Zero)
                LibUsb.Exit(ctx);
        }
    }

    private static Exception Fail(string what, int rc)
    {
        string msg = $"{what} に失敗しました ({LibUsb.ErrorString(rc)} / code={rc})";
        return rc switch
        {
            LibUsb.ErrorAccess => new UnauthorizedAccessException(
                $"{msg}。Linux では udev ルール等で USB デバイスへのアクセス権を確認してください。"),
            LibUsb.ErrorBusy or LibUsb.ErrorIo or LibUsb.ErrorNoDevice => new IOException(msg),
            _ => new InvalidOperationException(msg),
        };
    }

    public void Connect()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (IsOpen) return;

        try
        {
            int rc;
            try
            {
                rc = LibUsb.Init(out _ctx);
            }
            catch (DllNotFoundException ex)
            {
                throw new InvalidOperationException(
                    "libusb-1.0 が見つかりません。OS に libusb-1.0 をインストールしてください。", ex);
            }

            if (rc != LibUsb.Success || _ctx == IntPtr.Zero)
                throw Fail("libusb の初期化", rc);

            nint count = LibUsb.GetDeviceList(_ctx, out IntPtr* list);
            if (count < 0 || list is null)
                throw Fail("USB デバイスの列挙", (int)count);

            try
            {
                IntPtr target = IntPtr.Zero;
                for (nint i = 0; i < count; i++)
                {
                    if (LibUsb.GetDeviceDescriptor(list[i], out var desc) == LibUsb.Success &&
                        desc.idVendor == VendorId &&
                        desc.idProduct == ProductId)
                    {
                        target = list[i];
                        break;
                    }
                }

                if (target == IntPtr.Zero)
                    throw new IOException(
                        $"アダプタ (VID=0x{VendorId:X4} PID=0x{ProductId:X4}) が USB に見つかりません。");

                DiscoverInterfaces(target);

                rc = LibUsb.Open(target, out _handle);
                if (rc != LibUsb.Success || _handle == IntPtr.Zero)
                    throw Fail("libusb_open", rc);
            }
            finally
            {
                LibUsb.FreeDeviceList(list, 1);
            }

            Trace?.Invoke($"アダプタを開きました (VID=0x{VendorId:X4} PID=0x{ProductId:X4})");

            // Linux で cdc_acm が結合していても自動で切り離して使えるようにする。
            // 非対応環境では LIBUSB_ERROR_NOT_SUPPORTED が返るので無視する。
            int detachRc = LibUsb.SetAutoDetachKernelDriver(_handle, 1);
            if (detachRc != LibUsb.Success && detachRc != LibUsb.ErrorNotSupported)
                Trace?.Invoke($"WARN: auto_detach 設定が失敗しました ({LibUsb.ErrorString(detachRc)})");

            if (_controlInterface >= 0 && _controlInterface != _dataInterface)
            {
                rc = LibUsb.ClaimInterface(_handle, _controlInterface);
                if (rc != LibUsb.Success)
                    throw Fail($"CDC 制御インターフェース ({_controlInterface}) の取得", rc);
                _controlClaimed = true;
            }

            rc = LibUsb.ClaimInterface(_handle, _dataInterface);
            if (rc != LibUsb.Success)
                throw Fail($"CDC データインターフェース ({_dataInterface}) の取得", rc);
            _dataClaimed = true;

            ConfigureCdc();
            Thread.Sleep(SettleMilliseconds);
            DrainInput();
        }
        catch
        {
            Close();
            throw;
        }
    }

    private void DiscoverInterfaces(IntPtr dev)
    {
        LibUsb.ConfigDescriptor* cfg = null;
        int rc = LibUsb.GetActiveConfigDescriptor(dev, out cfg);
        if (rc != LibUsb.Success || cfg is null)
            rc = LibUsb.GetConfigDescriptor(dev, 0, out cfg);
        if (rc != LibUsb.Success || cfg is null)
            throw Fail("USB 構成ディスクリプタの取得", rc);

        try
        {
            _controlInterface = -1;
            _dataInterface = -1;
            _epIn = 0;
            _epOut = 0;

            for (int i = 0; i < cfg->bNumInterfaces; i++)
            {
                var intf = cfg->@interface[i];
                for (int a = 0; a < intf.num_altsetting; a++)
                {
                    var alt = intf.altsetting[a];

                    if (alt.bInterfaceClass == LibUsb.ClassCdcControl && _controlInterface < 0)
                        _controlInterface = alt.bInterfaceNumber;

                    if (alt.bInterfaceClass == LibUsb.ClassCdcData && _dataInterface < 0)
                    {
                        byte candIn = 0, candOut = 0;
                        ushort mpsIn = 64, mpsOut = 64;

                        for (int e = 0; e < alt.bNumEndpoints; e++)
                        {
                            var ep = alt.endpoint[e];
                            if ((ep.bmAttributes & LibUsb.TransferTypeMask) != LibUsb.TransferTypeBulk)
                                continue;

                            if ((ep.bEndpointAddress & LibUsb.EndpointDirectionMask) == LibUsb.EndpointIn)
                            {
                                if (candIn == 0)
                                {
                                    candIn = ep.bEndpointAddress;
                                    mpsIn = ep.wMaxPacketSize > 0 ? ep.wMaxPacketSize : (ushort)64;
                                }
                            }
                            else
                            {
                                if (candOut == 0)
                                {
                                    candOut = ep.bEndpointAddress;
                                    mpsOut = ep.wMaxPacketSize > 0 ? ep.wMaxPacketSize : (ushort)64;
                                }
                            }
                        }

                        if (candIn != 0 && candOut != 0)
                        {
                            _dataInterface = alt.bInterfaceNumber;
                            _epIn = candIn;
                            _epOut = candOut;
                            _maxPacketIn = mpsIn;
                            _maxPacketOut = mpsOut;
                        }
                    }
                }
            }
        }
        finally
        {
            LibUsb.FreeConfigDescriptor(cfg);
        }

        if (_dataInterface < 0 || _epIn == 0 || _epOut == 0)
            throw new InvalidOperationException("CDC データ用インターフェース (class 10) またはバルク転送エンドポイントが見つかりません。");

        if (_controlInterface < 0)
            _controlInterface = 0;

        Trace?.Invoke($"Bulk IN  ep=0x{_epIn:X2} max={_maxPacketIn} / Bulk OUT ep=0x{_epOut:X2} max={_maxPacketOut}");
    }

    /// <summary>
    /// CDC の回線設定と DTR/RTS。
    ///
    /// **これを送らないとバルク転送に応答が返らない。**
    /// SerialPort を開くとドライバが同じことをしているので、
    /// シリアル版には現れなかった手順。
    /// </summary>
    private void ConfigureCdc()
    {
        // SET_LINE_CODING (0x20): [u32 baud][u8 stopBits][u8 parity][u8 dataBits]
        byte[] coding = new byte[7];
        BitConverter.TryWriteBytes(coding.AsSpan(0, 4), BaudRate);
        coding[4] = 0; // 1 ストップビット
        coding[5] = 0; // パリティなし
        coding[6] = 8; // 8 データビット

        ushort ctrlIndex = (ushort)_controlInterface;

        fixed (byte* p = coding)
        {
            int rc = LibUsb.ControlTransfer(
                _handle,
                bmRequestType: 0x21, // ホスト→デバイス / クラス / インターフェース
                bRequest: 0x20,
                wValue: 0,
                wIndex: ctrlIndex,
                data: p,
                wLength: (ushort)coding.Length,
                timeout: 1000);
            if (rc < 0) throw Fail("SET_LINE_CODING", rc);
        }
        Trace?.Invoke($"SET_LINE_CODING {BaudRate} 8N1");

        // SET_CONTROL_LINE_STATE (0x22): DTR|RTS
        int rc2 = LibUsb.ControlTransfer(
            _handle,
            bmRequestType: 0x21,
            bRequest: 0x22,
            wValue: 0x0003,
            wIndex: ctrlIndex,
            data: null,
            wLength: 0,
            timeout: 1000);
        if (rc2 < 0) throw Fail("SET_CONTROL_LINE_STATE", rc2);
        Trace?.Invoke("SET_CONTROL_LINE_STATE DTR|RTS");
    }

    /// <summary>残っている受信データを捨てる。シリアル版の DrainInput と同じ役目。</summary>
    public void DrainInput()
    {
        if (!IsOpen) return;

        var junk = new byte[Math.Max((int)_maxPacketIn, 64)];
        fixed (byte* p = junk)
        {
            for (int i = 0; i < 32; i++)
            {
                int rc = LibUsb.BulkTransfer(_handle, _epIn, p, junk.Length, out int transferred, 50);
                if (transferred > 0)
                    Trace?.Invoke($"残留 {transferred} バイトを破棄");
                if (rc != LibUsb.Success || transferred == 0)
                    break;
            }
        }
    }

    public void Write(ReadOnlySpan<byte> data)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsOpen) throw new InvalidOperationException("USB チャネルが開かれていません。");
        if (data.IsEmpty) return;

        uint timeoutMs = (uint)Math.Max(1, WriteTimeout);
        int sent = 0;

        fixed (byte* p = data)
        {
            while (sent < data.Length)
            {
                int rc = LibUsb.BulkTransfer(
                    _handle, _epOut, p + sent, data.Length - sent, out int transferred, timeoutMs);

                if (transferred > 0)
                    sent += transferred;

                if (rc == LibUsb.Success)
                {
                    if (transferred == 0)
                        throw new IOException("バルク書き込みが 0 バイトで完了しました。");
                    continue;
                }

                if (rc == LibUsb.ErrorTimeout)
                {
                    if (sent < data.Length)
                        throw new TimeoutException("バルク書き込みが待ち時間を過ぎました。");
                    break;
                }

                if (rc == LibUsb.ErrorPipe)
                    Recover(_epOut);

                throw Fail("バルク書き込み", rc);
            }
        }
    }

    /// <summary>
    /// 要求した長さが揃うまで読み足し、実際に読めた長さを返す。
    ///
    /// **1 回のバルク読み出しでは揃わないことがある。**
    /// 実測では 12 バイトの状態応答が 8 バイトと 4 バイトに分かれて届いた。
    /// シリアル版の TryReadExact と同じ考えで、揃うまで繰り返す。
    /// </summary>
    public int ReadExact(Span<byte> destination, TimeSpan timeout)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsOpen) throw new InvalidOperationException("USB チャネルが開かれていません。");
        if (destination.IsEmpty) return 0;

        int total = 0;
        var deadline = DateTime.UtcNow + timeout;

        fixed (byte* basePtr = destination)
        {
            while (total < destination.Length)
            {
                var remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero) break;

                uint timeoutMs = (uint)Math.Max(1, (int)remaining.TotalMilliseconds);
                int rc = LibUsb.BulkTransfer(
                    _handle, _epIn, basePtr + total, destination.Length - total, out int transferred, timeoutMs);

                if (transferred > 0)
                    total += transferred;

                if (rc == LibUsb.Success)
                {
                    if (transferred == 0) break;
                    continue;
                }

                if (rc == LibUsb.ErrorTimeout)
                {
                    if (transferred == 0 || DateTime.UtcNow >= deadline)
                        break;
                    continue;
                }

                if (rc == LibUsb.ErrorPipe)
                    Recover(_epIn);

                throw Fail("バルク読み出し", rc);
            }
        }
        return total;
    }

    /// <summary>ストール (PIPE エラー) したエンドポイントを復旧させる。</summary>
    private void Recover(byte endpoint)
    {
        if (_handle == IntPtr.Zero) return;
        LibUsb.ClearHalt(_handle, endpoint);
        Thread.Sleep(50);
    }

    // ------------------------------------------------------------------
    // IRfcaByteChannel
    // ------------------------------------------------------------------

    /// <summary>画面の一覧に出す名前。シリアルポートではないと分かる形にしてある。</summary>
    public string Name => LibUsbAdapter.EntryName;

    public bool IsOpen => _handle != IntPtr.Zero && _dataClaimed;

    /// <summary>VID/PID で探すので、ハブ経由でも直結でも同じように見つかる。</summary>
    public bool IsStillPresent => IsPresent();

    public void Open()
    {
        if (!IsOpen) Connect();
    }

    public void Close()
    {
        if (_handle != IntPtr.Zero)
        {
            if (_dataClaimed && _dataInterface >= 0)
            {
                LibUsb.ReleaseInterface(_handle, _dataInterface);
                _dataClaimed = false;
            }
            if (_controlClaimed && _controlInterface >= 0)
            {
                LibUsb.ReleaseInterface(_handle, _controlInterface);
                _controlClaimed = false;
            }
            LibUsb.Close(_handle);
            _handle = IntPtr.Zero;
        }

        if (_ctx != IntPtr.Zero)
        {
            LibUsb.Exit(_ctx);
            _ctx = IntPtr.Zero;
        }

        _controlInterface = -1;
        _dataInterface = -1;
        _epIn = 0;
        _epOut = 0;
    }

    public void Write(byte[] buffer, int offset, int count)
        => Write(buffer.AsSpan(offset, count));

    /// <summary>
    /// 1 回のバルク読み出し。読めた分だけ返す。
    ///
    /// 待ち時間を過ぎたときは <see cref="TimeoutException"/> を投げる。
    /// SerialPort.Read と同じ約束にしておくことで、
    /// <c>RfcaLink</c> 側の読み足しループがそのまま使える。
    /// </summary>
    public int Read(byte[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (offset + count > buffer.Length)
            throw new ArgumentOutOfRangeException(nameof(count));

        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsOpen) throw new InvalidOperationException("USB チャネルが開かれていません。");
        if (count == 0) return 0;

        uint timeoutMs = (uint)Math.Max(1, ReadTimeout);
        int rc;
        int transferred;
        fixed (byte* p = buffer)
            rc = LibUsb.BulkTransfer(_handle, _epIn, p + offset, count, out transferred, timeoutMs);

        if (rc == LibUsb.Success)
            return transferred;

        if (rc == LibUsb.ErrorTimeout)
        {
            if (transferred > 0)
                return transferred;

            throw new TimeoutException("バルク読み出しが待ち時間を過ぎました。");
        }

        if (rc == LibUsb.ErrorPipe)
            Recover(_epIn);

        throw Fail("バルク読み出し", rc);
    }

    public int ReadTimeout { get; set; } = 500;

    public int WriteTimeout { get; set; } = 1000;

    /// <summary>
    /// バルク転送に「溜まっている量」という概念が無いので 0 を返す。
    ///
    /// 呼び出し側はこれが 0 なら捨てる処理を省くので、
    /// 捨てるのは <see cref="DiscardInBuffer"/> の側で必ず行う。
    /// </summary>
    public int BytesToRead => 0;

    /// <summary>書き込みは同期的に完了するので、送信待ちは常に無い。</summary>
    public int BytesToWrite => 0;

    public void DiscardInBuffer() => DrainInput();

    /// <summary>送信側に溜める場所が無いので何もしない。</summary>
    public void DiscardOutBuffer() { }

    public string Describe() =>
        $"USB バルク転送 libusb (IN ep=0x{_epIn:X2} max={_maxPacketIn} / OUT ep=0x{_epOut:X2} max={_maxPacketOut}) / " +
        $"読み {ReadTimeout}ms / 書き {WriteTimeout}ms";

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Close();
    }
}
