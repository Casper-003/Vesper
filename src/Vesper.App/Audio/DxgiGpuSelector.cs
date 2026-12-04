using System.Runtime.InteropServices;

namespace Vesper.App.Audio;

internal sealed record DxgiAdapterChoice(int? DeviceId, string Description, bool IsHardware);

internal static unsafe class DxgiGpuSelector
{
    private static readonly Guid IidDxgiFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private static readonly Guid IidDxgiFactory6 = new("c1b6694f-ff09-44a9-b03c-77900a0a4d17");
    private static readonly Guid IidDxgiAdapter1 = new("29038f61-3839-4626-91fd-086879011a05");

    private const uint DxgiGpuPreferenceHighPerformance = 2;
    private const uint DxgiAdapterFlagSoftware = 2;
    private const int DxgiErrorNotFound = unchecked((int)0x887A0002);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DxgiAdapterDesc1
    {
        public fixed char Description[128];
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public uint AdapterLuidLow;
        public int AdapterLuidHigh;
        public uint Flags;
    }

    private sealed record EnumeratedAdapter(int Index, string Description, ulong Luid, nuint DedicatedVram, bool IsSoftware);

    public static DxgiAdapterChoice DetectPreferredAdapter()
    {
        nint factory1 = 0;
        nint factory6 = 0;
        try
        {
            Guid iid1 = IidDxgiFactory1;
            int hr = CreateDXGIFactory1(in iid1, out factory1);
            if (hr < 0 || factory1 == 0)
                return new DxgiAdapterChoice(null, "CPU (DXGI 不可用)", false);

            // Enumerate all adapters in DXGI index order (matching DirectML deviceId indices).
            var adapters = new List<EnumeratedAdapter>();
            for (uint i = 0; i < 16; i++)
            {
                nint adapter = 0;
                int enumHr = CallEnumAdapters1(factory1, i, out adapter);
                if (enumHr == DxgiErrorNotFound || enumHr < 0 || adapter == 0) break;
                try
                {
                    if (TryGetDesc1(adapter, out var desc))
                    {
                        ulong luid = ((ulong)(uint)desc.AdapterLuidHigh << 32) | desc.AdapterLuidLow;
                        string name = ReadFixedString(desc.Description, 128);
                        bool isSw = (desc.Flags & DxgiAdapterFlagSoftware) != 0;
                        adapters.Add(new EnumeratedAdapter((int)i, name, luid, desc.DedicatedVideoMemory, isSw));
                    }
                }
                finally
                {
                    ReleaseCom(adapter);
                }
            }

            if (adapters.Count == 0)
                return new DxgiAdapterChoice(null, "CPU (未检测到显示适配器)", false);

            // Prefer IDXGIFactory6.EnumAdapterByGpuPreference(HIGH_PERFORMANCE) and match its LUID back to EnumAdapters1 index.
            Guid iid6 = IidDxgiFactory6;
            if (QueryInterfaceCom(factory1, in iid6, out factory6) >= 0 && factory6 != 0)
            {
                Guid adapterIid = IidDxgiAdapter1;
                for (uint prefIdx = 0; prefIdx < 8; prefIdx++)
                {
                    nint prefAdapter = 0;
                    int prefHr = CallEnumAdapterByGpuPreference(factory6, prefIdx, DxgiGpuPreferenceHighPerformance, in adapterIid, out prefAdapter);
                    if (prefHr == DxgiErrorNotFound || prefHr < 0 || prefAdapter == 0) break;
                    try
                    {
                        if (TryGetDesc1(prefAdapter, out var desc) && (desc.Flags & DxgiAdapterFlagSoftware) == 0)
                        {
                            ulong prefLuid = ((ulong)(uint)desc.AdapterLuidHigh << 32) | desc.AdapterLuidLow;
                            var matched = adapters.FirstOrDefault(a => !a.IsSoftware && a.Luid == prefLuid);
                            if (matched is not null)
                            {
                                string vram = FormatVram(matched.DedicatedVram);
                                return new DxgiAdapterChoice(matched.Index, $"{matched.Description}{vram}", true);
                            }
                        }
                    }
                    finally
                    {
                        ReleaseCom(prefAdapter);
                    }
                }
            }

            // Fallback: pick hardware adapter with largest dedicated VRAM.
            var bestHw = adapters
                .Where(a => !a.IsSoftware)
                .OrderByDescending(a => a.DedicatedVram)
                .FirstOrDefault();
            if (bestHw is not null)
            {
                string vram = FormatVram(bestHw.DedicatedVram);
                return new DxgiAdapterChoice(bestHw.Index, $"{bestHw.Description}{vram}", true);
            }

            return new DxgiAdapterChoice(null, "CPU (仅软件适配器)", false);
        }
        catch
        {
            return new DxgiAdapterChoice(null, "CPU (GPU 探测异常)", false);
        }
        finally
        {
            ReleaseCom(factory6);
            ReleaseCom(factory1);
        }
    }

    private static string FormatVram(nuint bytes)
    {
        double gb = bytes / (1024.0 * 1024.0 * 1024.0);
        return gb >= 0.4 ? $" ({gb:F1} GB)" : "";
    }

    private static string ReadFixedString(char* ptr, int maxLen)
    {
        int len = 0;
        while (len < maxLen && ptr[len] != '\0') len++;
        return new string(ptr, 0, len).Trim();
    }

    private static int QueryInterfaceCom(nint unknown, in Guid iid, out nint ppv)
    {
        nint* vtable = *(nint**)unknown;
        var qi = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)vtable[0];
        Guid local = iid;
        nint outPtr = 0;
        int hr = qi(unknown, &local, &outPtr);
        ppv = outPtr;
        return hr;
    }

    private static void ReleaseCom(nint unknown)
    {
        if (unknown == 0) return;
        nint* vtable = *(nint**)unknown;
        var release = (delegate* unmanaged[Stdcall]<nint, uint>)vtable[2];
        release(unknown);
    }

    private static int CallEnumAdapters1(nint factory1, uint index, out nint adapter)
    {
        nint* vtable = *(nint**)factory1;
        // IDXGIFactory1::EnumAdapters1 is at slot 12
        var fn = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)vtable[12];
        nint ptr = 0;
        int hr = fn(factory1, index, &ptr);
        adapter = ptr;
        return hr;
    }

    private static int CallEnumAdapterByGpuPreference(nint factory6, uint index, uint preference, in Guid iid, out nint adapter)
    {
        nint* vtable = *(nint**)factory6;
        // IDXGIFactory6::EnumAdapterByGpuPreference is at slot 29
        var fn = (delegate* unmanaged[Stdcall]<nint, uint, uint, Guid*, nint*, int>)vtable[29];
        Guid local = iid;
        nint ptr = 0;
        int hr = fn(factory6, index, preference, &local, &ptr);
        adapter = ptr;
        return hr;
    }

    private static bool TryGetDesc1(nint adapter1, out DxgiAdapterDesc1 desc)
    {
        nint* vtable = *(nint**)adapter1;
        // IDXGIAdapter1::GetDesc1 is at slot 10
        var fn = (delegate* unmanaged[Stdcall]<nint, DxgiAdapterDesc1*, int>)vtable[10];
        DxgiAdapterDesc1 local = default;
        int hr = fn(adapter1, &local);
        desc = local;
        return hr >= 0;
    }

    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern int CreateDXGIFactory1(in Guid riid, out nint ppFactory);
}
