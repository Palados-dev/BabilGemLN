namespace BabilDoc.Core.Native;

using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

/// <summary>
/// Locally unique identifier struct for DXGI adapters.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct LUID
{
    public uint LowPart;
    public int HighPart;
}

/// <summary>
/// DXGI adapter description containing dedicated and shared video memory metrics.
/// </summary>
[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
public struct DXGI_ADAPTER_DESC1
{
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
    public string Description;
    public uint VendorId;
    public uint DeviceId;
    public uint SubSysId;
    public uint Revision;
    public UIntPtr DedicatedVideoMemory;
    public UIntPtr DedicatedSystemMemory;
    public UIntPtr SharedSystemMemory;
    public LUID AdapterLuid;
    public uint Flags;
}

/// <summary>
/// COM interface for DXGI Adapter version 1.
/// </summary>
[ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IDXGIAdapter1
{
    int SetPrivateData(ref Guid name, uint dataSize, IntPtr pData);
    int SetPrivateDataInterface(ref Guid name, object pUnknown);
    int GetPrivateData(ref Guid name, ref uint pDataSize, IntPtr pData);
    int GetParent(ref Guid riid, out object ppParent);

    int EnumOutputs(uint output, out IntPtr ppOutput);
    int GetDesc(IntPtr pDesc);
    int CheckInterfaceSupport(ref Guid interfaceName, out long pUmdVersion);

    int GetDesc1(out DXGI_ADAPTER_DESC1 pDesc);
}

/// <summary>
/// COM interface for DXGI Factory version 1.
/// </summary>
[ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IDXGIFactory1
{
    int SetPrivateData(ref Guid name, uint dataSize, IntPtr pData);
    int SetPrivateDataInterface(ref Guid name, object pUnknown);
    int GetPrivateData(ref Guid name, ref uint pDataSize, IntPtr pData);
    int GetParent(ref Guid riid, out object ppParent);

    int EnumAdapters(uint adapter, out IntPtr ppAdapter);
    int MakeWindowAssociation(IntPtr windowHandle, uint flags);
    int GetWindowAssociation(out IntPtr pWindowHandle);
    int CreateSwapChain(object pDevice, IntPtr pDesc, out IntPtr ppSwapChain);
    int CreateSoftwareAdapter(IntPtr module, out IntPtr ppAdapter);

    [PreserveSig]
    int EnumAdapters1(uint adapter, out IDXGIAdapter1 ppAdapter);
    int IsCurrent();
}

/// <summary>
/// Queries DirectX Graphics Infrastructure (DXGI) for dedicated GPU video memory.
/// </summary>
public static class VramDetector
{
    private static readonly Guid IidFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private const uint DxgiAdapterFlagSoftware = 2;

    [DllImport("dxgi.dll", PreserveSig = true)]
    private static extern int CreateDXGIFactory1(ref Guid riid, out IDXGIFactory1 ppFactory);

    /// <summary>
    /// Retrieves total dedicated video memory in bytes across discrete physical GPUs.
    /// Excludes software rasterizer adapters.
    /// </summary>
    public static long GetDedicatedVramBytes()
    {
        if (!OperatingSystem.IsWindows())
        {
            return 0;
        }

        try
        {
            Guid factoryGuid = IidFactory1;
            int hr = CreateDXGIFactory1(ref factoryGuid, out var factory);
            if (hr != 0 || factory == null)
            {
                return 0;
            }

            ulong maxVram = 0;
            uint adapterIndex = 0;

            try
            {
                while (factory.EnumAdapters1(adapterIndex, out var adapter) == 0)
                {
                    try
                    {
                        adapter.GetDesc1(out var desc);
                        // Filter out software rasterizers (DXGI_ADAPTER_FLAG_SOFTWARE = 2)
                        if ((desc.Flags & DxgiAdapterFlagSoftware) == 0)
                        {
                            ulong vram = desc.DedicatedVideoMemory.ToUInt64();
                            if (vram > maxVram)
                            {
                                maxVram = vram;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"Error querying adapter description: {ex.Message}");
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(adapter);
                    }
                    adapterIndex++;
                }
            }
            finally
            {
                Marshal.ReleaseComObject(factory);
            }

            return (long)maxVram;
        }
        catch (DllNotFoundException ex)
        {
            Debug.WriteLine($"dxgi.dll not found on system: {ex.Message}");
            return 0;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"DXGI query failed: {ex.Message}");
            return 0;
        }
    }

    /// <summary>
    /// Retrieves dedicated video memory converted to megabytes.
    /// </summary>
    public static long GetDedicatedVramMb() => GetDedicatedVramBytes() / (1024 * 1024);
}
