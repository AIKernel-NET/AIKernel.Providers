using System.Runtime.InteropServices;
using AIKernel.Core.Memory;
using AIKernel.Kernel.Memory;
using Microsoft.Win32.SafeHandles;

namespace AIKernel.Providers.Wan.Runtime;

/// <summary>Private worker bridge for Linux CUDA. All shards share one AIKernel virtual memory budget.</summary>
public sealed class WanWeightPages : IVirtualMemorySource, IDisposable
{
    const int PageBytes = 4 << 20;
    readonly List<Shard> shards = [];
    readonly VirtualMemorySpace arena;
    readonly int ordinal;
    sealed record Shard(SafeFileHandle File, long Size, long First, long Pages);

    /// <summary>Binds verified, read-only shards to a shared paged CUDA address space.</summary>
    public WanWeightPages(string[] verifiedFiles, string swapDirectory, int deviceOrdinal, int hostPages, int gpuPages)
    {
        if (hostPages is < 1 or > 128 || gpuPages is < 1 or > 256)
            throw new ArgumentOutOfRangeException(nameof(gpuPages));
        ordinal = deviceOrdinal;
        CheckDevice();
        try
        {
            long first = 0;
            foreach (string path in verifiedFiles)
            {
                var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess);
                try
                {
                    long bytes = RandomAccess.GetLength(file);
                    if (bytes <= 0) throw new InvalidDataException("Empty Wan shard.");
                    long pages = checked((bytes - 1) / PageBytes + 1);
                    shards.Add(new(file, bytes, first, pages));
                    first = checked(first + pages);
                }
                catch { file.Dispose(); throw; }
            }
            arena = new VirtualMemorySpace(first, PageBytes, hostPages, swapDirectory, gpuPages, new CudaPages(), this);
        }
        catch { foreach (var shard in shards) shard.File.Dispose(); throw; }
    }

    void CheckDevice()
    {
        Driver.Check(Driver.cuCtxGetDevice(out int actual));
        if (actual != ordinal) throw new InvalidOperationException("CUDA context differs from selected placement.");
    }

    void IVirtualMemorySource.ReadBlock(long index, Span<byte> destination)
    {
        var shard = shards.First(s => index >= s.First && index - s.First < s.Pages);
        long offset = (index - shard.First) * PageBytes;
        int length = (int)Math.Min(PageBytes, shard.Size - offset);
        int done = 0;
        while (done < length)
        {
            int count = RandomAccess.Read(shard.File, destination[done..length], offset + done);
            if (count == 0) throw new EndOfStreamException();
            done += count;
        }
        destination[length..].Clear();
    }

    /// <summary>Copies verified source bytes into a worker-owned CUDA allocation.</summary>
    public void Copy(int shardIndex, long offset, long bytes, ulong destination)
    {
        CheckDevice();
        ObjectDisposedException.ThrowIf(disposed, this);
        var shard = shards[shardIndex];
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (bytes <= 0 || bytes > shard.Size || offset > shard.Size - bytes) throw new ArgumentOutOfRangeException(nameof(bytes));
        Driver.Check(Driver.cuMemGetAddressRange_v2(out ulong start, out nuint size, destination));
        if (destination < start || (ulong)bytes > size || destination - start > size - (ulong)bytes)
            throw new ArgumentOutOfRangeException(nameof(destination));
        while (bytes > 0)
        {
            int skip = (int)(offset % PageBytes);
            int count = (int)Math.Min(PageBytes - skip, bytes);
            ulong address = destination;
            arena.UseDeviceBlock(shard.First + offset / PageBytes,
                page => ((CudaPage)page).CopyTo(address, skip, count));
            offset += count;
            destination += (uint)count;
            bytes -= count;
        }
    }

    /// <summary>Observed device page admissions.</summary>
    public long PageIns => arena.GetStatistics().DevicePageIns;
    /// <summary>Observed backing-source page reads.</summary>
    public long BackingReads => arena.GetStatistics().BackingReads;
    bool disposed;
    /// <summary>Releases owned resources.</summary>
    public void Dispose()
    {
        if (disposed) return;
        CheckDevice();
        try { arena.Dispose(); }
        finally { foreach (var shard in shards) shard.File.Dispose(); disposed = true; }
    }

    sealed class CudaPages : IVirtualMemoryDevice
    {
        public IVirtualMemoryDeviceBlock Upload(ReadOnlySpan<byte> bytes) => new CudaPage(bytes);
    }

    sealed unsafe class CudaPage : IVirtualMemoryDeviceBlock
    {
        ulong pointer;
        readonly int length;
        public CudaPage(ReadOnlySpan<byte> bytes)
        {
            length = bytes.Length;
            Driver.Check(Driver.cuMemAlloc_v2(out pointer, (nuint)length));
            try { fixed (byte* data = bytes) Driver.Check(Driver.cuMemcpyHtoD_v2(pointer, data, (nuint)length)); }
            catch { Dispose(); throw; }
        }
        public void CopyTo(ulong to, int skip, int count) =>
            Driver.Check(Driver.cuMemcpyDtoD_v2(to, pointer + (uint)skip, (nuint)count));
        public void Download(Span<byte> target)
        {
            if (target.Length != length) throw new ArgumentException("Unexpected page length.");
            fixed (byte* data = target) Driver.Check(Driver.cuMemcpyDtoH_v2(data,pointer,(nuint)length));
        }
        /// <summary>Releases owned resources.</summary>
        public void Dispose()
        {
            if (pointer == 0) return;
            Driver.Check(Driver.cuMemFree_v2(pointer));
            pointer = 0;
        }
    }

    static unsafe class Driver
    {
        const string Lib = "libcuda.so.1";
        [DllImport(Lib)] internal static extern int cuCtxGetDevice(out int device);
        [DllImport(Lib)] internal static extern int cuMemAlloc_v2(out ulong address, nuint bytes);
        [DllImport(Lib)] internal static extern int cuMemFree_v2(ulong address);
        [DllImport(Lib)] internal static extern int cuMemGetAddressRange_v2(out ulong start, out nuint bytes, ulong pointer);
        [DllImport(Lib)] internal static extern int cuMemcpyHtoD_v2(ulong destination, byte* source, nuint bytes);
        [DllImport(Lib)] internal static extern int cuMemcpyDtoH_v2(byte* destination, ulong source, nuint bytes);
        [DllImport(Lib)] internal static extern int cuMemcpyDtoD_v2(ulong destination, ulong source, nuint bytes);
        internal static void Check(int status)
        {
            if (status == 2) throw new OutOfMemoryException("CUDA page allocation failed.");
            if (status != 0) throw new InvalidOperationException($"CUDA page operation failed ({status}).");
        }
    }
}
