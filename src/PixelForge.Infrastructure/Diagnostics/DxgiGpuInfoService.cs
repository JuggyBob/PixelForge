using System.Runtime.InteropServices;
using PixelForge.Application.Models;
using PixelForge.Domain.Interfaces;
using PixelForge.Domain.Models;

namespace PixelForge.Infrastructure.Diagnostics;

/// <summary>
/// DXGI-backed GPU memory query. WMI's Win32_VideoController.AdapterRAM is a
/// 32-bit value that truncates at 4 GB, so dedicated/shared video memory is
/// read from <c>DXGI_ADAPTER_DESC1</c> instead, and the local-segment budget
/// from <c>IDXGIAdapter3.QueryVideoMemoryInfo</c> when available (falling
/// back to the descriptor's dedicated memory). Never throws: when DXGI is
/// unavailable an "Unknown" result with zero bytes is returned.
///
/// Implementation note: the DXGI interfaces are called through raw vtable
/// slots (plain IntPtr buffers) rather than managed COM interface imports.
/// The factory/adapter interfaces inherit IDXGIObject (GetPrivateData,
/// SetPrivateData, SetPrivateDataInterface, GetParent), which shifts every
/// subsequent vtable slot by four; hand-written COM interface declarations
/// that omit those inherited methods call the wrong slots (observed as
/// E_POINTER from GetDesc1 and zero-filled descriptors from GetDesc).
/// Correct slots used here: IDXGIFactory1::EnumAdapters1 = 12,
/// IDXGIAdapter1::GetDesc1 = 10, IDXGIAdapter3::QueryVideoMemoryInfo = 14
/// (each after the 3 IUnknown slots).
/// </summary>
public sealed class DxgiGpuInfoService : IGpuMemoryService
{
    private static readonly Guid Factory1Iid = new("7B7166EC-21C7-44AE-B21A-C9AE321AE369");
    private static readonly Guid Adapter3Iid = new("6E51B1DC-05C3-4BFE-BFCB-5E6A3E1D3809");
    private const int AdapterFlagSoftware = 0x2;
    private const int Desc1Size = 312;

    public Task<GpuMemoryInfo> GetAsync(CancellationToken cancellationToken = default)
    {
        return Task.Run(QueryBestAdapter, cancellationToken);
    }

    public Task<IReadOnlyList<GpuMemoryInfo>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        return Task.Run(() => (IReadOnlyList<GpuMemoryInfo>)QueryAllAdapters(), cancellationToken);
    }

    private static GpuMemoryInfo QueryBestAdapter()
    {
        var adapters = QueryAllAdapters();
        if (adapters.Count == 0) return Unknown();
        // Prefer the first adapter with dedicated memory (hardware adapters
        // report it; software renderers report 0), else the first adapter.
        return adapters.FirstOrDefault(a => a.DedicatedBytes > 0) ?? adapters[0];
    }

    private static List<GpuMemoryInfo> QueryAllAdapters()
    {
        var adapters = new List<(IntPtr Adapter, string Description, uint VendorId, ulong Dedicated, ulong Shared, uint Flags)>();
        var result = new List<GpuMemoryInfo>();
        IntPtr factoryPtr = IntPtr.Zero;
        try
        {
            var factoryIid = Factory1Iid;
            var hr = CreateDXGIFactory1(ref factoryIid, out factoryPtr);
            if (hr != 0 || factoryPtr == IntPtr.Zero) return result;

            var factoryVTable = Marshal.ReadIntPtr(factoryPtr);
            var enumAdapters1 = Marshal.GetDelegateForFunctionPointer<EnumAdapters1Delegate>(
                Marshal.ReadIntPtr(factoryVTable, 12 * IntPtr.Size));

            for (uint i = 0; ; i++)
            {
                hr = enumAdapters1(factoryPtr, i, out var adapterPtr);
                if (hr != 0 || adapterPtr == IntPtr.Zero) break;
                try
                {
                    if (TryGetDesc1(adapterPtr, out var desc))
                        adapters.Add((adapterPtr, desc.Description, desc.VendorId, desc.Dedicated, desc.Shared, desc.Flags));
                    else
                        Marshal.Release(adapterPtr);
                }
                catch
                {
                    Marshal.Release(adapterPtr);
                }
            }

            foreach (var a in adapters)
            {
                var dedicated = a.Dedicated;
                if (dedicated > 0)
                {
                    var budget = QueryLocalSegmentBudget(a.Adapter);
                    if (budget > 0) dedicated = (ulong)budget;
                }
                result.Add(new GpuMemoryInfo
                {
                    AdapterName = string.IsNullOrWhiteSpace(a.Description)
                        ? "Unknown GPU" : a.Description.Trim(),
                    Vendor = VendorFor(a.VendorId, a.Description),
                    DedicatedBytes = (long)Math.Min(dedicated, long.MaxValue),
                    SharedBytes = (long)Math.Min(a.Shared, long.MaxValue)
                });
            }
            return result;
        }
        catch (Exception)
        {
            return result;
        }
        finally
        {
            foreach (var (adapter, _, _, _, _, _) in adapters)
            {
                try { Marshal.Release(adapter); } catch { }
            }
            if (factoryPtr != IntPtr.Zero)
            {
                try { Marshal.Release(factoryPtr); } catch { }
            }
        }
    }

    private readonly struct DescInfo
    {
        public DescInfo(string description, uint vendorId, ulong dedicated, ulong shared, uint flags)
        {
            Description = description;
            VendorId = vendorId;
            Dedicated = dedicated;
            Shared = shared;
            Flags = flags;
        }

        public string Description { get; }
        public uint VendorId { get; }
        public ulong Dedicated { get; }
        public ulong Shared { get; }
        public uint Flags { get; }
    }

    private static bool TryGetDesc1(IntPtr adapterPtr, out DescInfo desc)
    {
        desc = default;
        var buffer = Marshal.AllocHGlobal(Desc1Size);
        try
        {
            for (var i = 0; i < Desc1Size; i++) Marshal.WriteByte(buffer, i, 0);
            var vtable = Marshal.ReadIntPtr(adapterPtr);
            var getDesc1 = Marshal.GetDelegateForFunctionPointer<GetDesc1Delegate>(
                Marshal.ReadIntPtr(vtable, 10 * IntPtr.Size));
            if (getDesc1(adapterPtr, buffer) != 0) return false;
            var bytes = new byte[Desc1Size];
            Marshal.Copy(buffer, bytes, 0, Desc1Size);
            var description = System.Text.Encoding.Unicode.GetString(bytes, 0, 256).TrimEnd('\0').Trim();
            desc = new DescInfo(
                description,
                BitConverter.ToUInt32(bytes, 256),
                BitConverter.ToUInt64(bytes, 272),
                BitConverter.ToUInt64(bytes, 288),
                BitConverter.ToUInt32(bytes, 304));
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static long QueryLocalSegmentBudget(IntPtr adapterPtr)
    {
        IntPtr adapter3Ptr = IntPtr.Zero;
        try
        {
            var iid = Adapter3Iid;
            if (Marshal.QueryInterface(adapterPtr, ref iid, out adapter3Ptr) != 0 ||
                adapter3Ptr == IntPtr.Zero)
                return 0;

            var vtable = Marshal.ReadIntPtr(adapter3Ptr);
            var queryInfo = Marshal.GetDelegateForFunctionPointer<QueryVideoMemoryInfoDelegate>(
                Marshal.ReadIntPtr(vtable, 14 * IntPtr.Size));
            var buffer = Marshal.AllocHGlobal(32);
            try
            {
                for (var i = 0; i < 32; i++) Marshal.WriteByte(buffer, i, 0);
                // DXGI_QUERY_VIDEO_MEMORY_INFO: CurrentUsage, Budget,
                // CurrentAvailability, Reserved[2]. Only Budget (offset 8) is read.
                if (queryInfo(adapter3Ptr, 0, 0, buffer) != 0) return 0;
                var bytes = new byte[32];
                Marshal.Copy(buffer, bytes, 0, 32);
                return (long)BitConverter.ToUInt64(bytes, 8);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch (Exception)
        {
            return 0;
        }
        finally
        {
            if (adapter3Ptr != IntPtr.Zero)
            {
                try { Marshal.Release(adapter3Ptr); } catch { }
            }
        }
    }

    private static string VendorFor(uint vendorId, string description) => vendorId switch
    {
        0x10DE => "NVIDIA",
        0x1002 => "AMD",
        0x8086 => "Intel",
        _ => GpuBackendSelector.NormalizeVendor(description)
    };

    private static GpuMemoryInfo Unknown() => new()
    {
        AdapterName = "Unknown GPU",
        Vendor = "Unknown",
        DedicatedBytes = 0,
        SharedBytes = 0
    };

    [DllImport("dxgi.dll", PreserveSig = true)]
    private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr ppFactory);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumAdapters1Delegate(IntPtr self, uint i, out IntPtr adapter);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDesc1Delegate(IntPtr self, IntPtr desc);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int QueryVideoMemoryInfoDelegate(IntPtr self, uint nodeIndex, uint segmentGroup, IntPtr info);
}
