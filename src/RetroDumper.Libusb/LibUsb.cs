using System.Reflection;
using System.Runtime.InteropServices;

namespace RetroDumper.Libusb;

/// <summary>
/// libusb-1.0 のネイティブ API 呼び出し。
///
/// NuGet パッケージを追加せず、OS に導入済みの libusb-1.0 共有ライブラリを
/// <see cref="NativeLibrary"/> 経由で解決して直接呼ぶ。
/// </summary>
internal static unsafe class LibUsb
{
    private const string LibName = "libusb-1.0";

    public const int Success = 0;
    public const int ErrorIo = -1;
    public const int ErrorInvalidParam = -2;
    public const int ErrorAccess = -3;
    public const int ErrorNoDevice = -4;
    public const int ErrorNotFound = -5;
    public const int ErrorBusy = -6;
    public const int ErrorTimeout = -7;
    public const int ErrorOverflow = -8;
    public const int ErrorPipe = -9;
    public const int ErrorInterrupted = -10;
    public const int ErrorNoMem = -11;
    public const int ErrorNotSupported = -12;
    public const int ErrorOther = -99;

    public const byte ClassCdcControl = 0x02;
    public const byte ClassCdcData = 0x0A;
    public const byte TransferTypeMask = 0x03;
    public const byte TransferTypeBulk = 0x02;
    public const byte EndpointDirectionMask = 0x80;
    public const byte EndpointIn = 0x80;

    static LibUsb()
    {
        NativeLibrary.SetDllImportResolver(typeof(LibUsb).Assembly, ResolveLibrary);
    }

    private static IntPtr ResolveLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (libraryName != LibName)
            return IntPtr.Zero;

        foreach (string candidate in GetLibraryCandidates())
        {
            if (Path.IsPathRooted(candidate))
            {
                if (NativeLibrary.TryLoad(candidate, out IntPtr handle))
                    return handle;
            }
            else if (NativeLibrary.TryLoad(candidate, assembly, searchPath, out IntPtr handle))
            {
                return handle;
            }
        }

        return IntPtr.Zero;
    }

    private static string[] GetLibraryCandidates()
    {
        if (OperatingSystem.IsLinux())
        {
            return
            [
                "libusb-1.0.so.0",
                "libusb-1.0.so",
                "/usr/lib/libusb-1.0.so.0",
                "/usr/lib64/libusb-1.0.so.0",
                "/usr/lib/x86_64-linux-gnu/libusb-1.0.so.0",
                "/usr/lib/aarch64-linux-gnu/libusb-1.0.so.0",
            ];
        }

        return ["libusb-1.0"];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DeviceDescriptor
    {
        public byte bLength;
        public byte bDescriptorType;
        public ushort bcdUSB;
        public byte bDeviceClass;
        public byte bDeviceSubClass;
        public byte bDeviceProtocol;
        public byte bMaxPacketSize0;
        public ushort idVendor;
        public ushort idProduct;
        public ushort bcdDevice;
        public byte iManufacturer;
        public byte iProduct;
        public byte iSerialNumber;
        public byte bNumConfigurations;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct EndpointDescriptor
    {
        public byte bLength;
        public byte bDescriptorType;
        public byte bEndpointAddress;
        public byte bmAttributes;
        public ushort wMaxPacketSize;
        public byte bInterval;
        public byte bRefresh;
        public byte bSynchAddress;
        public byte* extra;
        public int extra_length;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct InterfaceDescriptor
    {
        public byte bLength;
        public byte bDescriptorType;
        public byte bInterfaceNumber;
        public byte bAlternateSetting;
        public byte bNumEndpoints;
        public byte bInterfaceClass;
        public byte bInterfaceSubClass;
        public byte bInterfaceProtocol;
        public byte iInterface;
        public EndpointDescriptor* endpoint;
        public byte* extra;
        public int extra_length;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Interface
    {
        public InterfaceDescriptor* altsetting;
        public int num_altsetting;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ConfigDescriptor
    {
        public byte bLength;
        public byte bDescriptorType;
        public ushort wTotalLength;
        public byte bNumInterfaces;
        public byte bConfigurationValue;
        public byte iConfiguration;
        public byte bmAttributes;
        public byte MaxPower;
        public Interface* @interface;
        public byte* extra;
        public int extra_length;
    }

    [DllImport(LibName, EntryPoint = "libusb_init")]
    public static extern int Init(out IntPtr ctx);

    [DllImport(LibName, EntryPoint = "libusb_exit")]
    public static extern void Exit(IntPtr ctx);

    [DllImport(LibName, EntryPoint = "libusb_strerror")]
    private static extern IntPtr StrErrorNative(int errcode);

    [DllImport(LibName, EntryPoint = "libusb_get_device_list")]
    public static extern nint GetDeviceList(IntPtr ctx, out IntPtr* list);

    [DllImport(LibName, EntryPoint = "libusb_free_device_list")]
    public static extern void FreeDeviceList(IntPtr* list, int unrefDevices);

    [DllImport(LibName, EntryPoint = "libusb_get_device_descriptor")]
    public static extern int GetDeviceDescriptor(IntPtr dev, out DeviceDescriptor desc);

    [DllImport(LibName, EntryPoint = "libusb_get_active_config_descriptor")]
    public static extern int GetActiveConfigDescriptor(IntPtr dev, out ConfigDescriptor* config);

    [DllImport(LibName, EntryPoint = "libusb_get_config_descriptor")]
    public static extern int GetConfigDescriptor(IntPtr dev, byte configIndex, out ConfigDescriptor* config);

    [DllImport(LibName, EntryPoint = "libusb_free_config_descriptor")]
    public static extern void FreeConfigDescriptor(ConfigDescriptor* config);

    [DllImport(LibName, EntryPoint = "libusb_open")]
    public static extern int Open(IntPtr dev, out IntPtr devHandle);

    [DllImport(LibName, EntryPoint = "libusb_close")]
    public static extern void Close(IntPtr devHandle);

    [DllImport(LibName, EntryPoint = "libusb_set_auto_detach_kernel_driver")]
    public static extern int SetAutoDetachKernelDriver(IntPtr devHandle, int enable);

    [DllImport(LibName, EntryPoint = "libusb_claim_interface")]
    public static extern int ClaimInterface(IntPtr devHandle, int interfaceNumber);

    [DllImport(LibName, EntryPoint = "libusb_release_interface")]
    public static extern int ReleaseInterface(IntPtr devHandle, int interfaceNumber);

    [DllImport(LibName, EntryPoint = "libusb_clear_halt")]
    public static extern int ClearHalt(IntPtr devHandle, byte endpoint);

    [DllImport(LibName, EntryPoint = "libusb_control_transfer")]
    public static extern int ControlTransfer(
        IntPtr devHandle,
        byte bmRequestType,
        byte bRequest,
        ushort wValue,
        ushort wIndex,
        byte* data,
        ushort wLength,
        uint timeout);

    [DllImport(LibName, EntryPoint = "libusb_bulk_transfer")]
    public static extern int BulkTransfer(
        IntPtr devHandle,
        byte endpoint,
        byte* data,
        int length,
        out int transferred,
        uint timeout);

    public static string ErrorString(int errcode)
    {
        try
        {
            IntPtr p = StrErrorNative(errcode);
            return Marshal.PtrToStringUTF8(p) ?? $"err={errcode}";
        }
        catch
        {
            return $"err={errcode}";
        }
    }
}
