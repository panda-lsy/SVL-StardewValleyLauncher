#if SVL_A7_HARMONY_V243 || SVL_PCSMAPI_HARMONY
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using MonoMod.Core.Platforms;
using MonoMod.Core.Platforms.Memory;
using MonoMod.Utils;

namespace SVL.Android;

/// <summary>
/// MonoMod 1.3.6 Android ARM64 adapter shared by the PC SMAPI host and Debug probes.
/// Uses Bionic SetLastError=true P/Invokes and libsvl_icache.so for cache coherency.
/// </summary>
internal sealed class SvlAndroidMonoModSystem : ISystem
{
    private const int ProtNone = 0;
    private const int ProtRead = 1;
    private const int ProtWrite = 2;
    private const int ProtExec = 4;
    private const int MapPrivate = 0x02;
    private const int MapAnonymous = 0x20;
    private const int MapFixedNoReplace = 0x100000;
    private const int OCloexec = 0x80000;

    [DllImport("libc", EntryPoint = "mmap", SetLastError = true)]
    private static extern nint NativeMmap(nint addr, nuint length, int prot, int flags, int fd, nint offset);

    [DllImport("libc", EntryPoint = "munmap", SetLastError = true)]
    private static extern int NativeMunmap(nint addr, nuint length);

    [DllImport("libc", EntryPoint = "mprotect", SetLastError = true)]
    private static extern int NativeMprotect(nint addr, nuint length, int prot);

    [DllImport("libc", EntryPoint = "mincore", SetLastError = true)]
    private static extern int NativeMincore(nint addr, nuint length, out byte vec);

    [DllImport("libc", EntryPoint = "pipe2", SetLastError = true)]
    private static extern int NativePipe2(int[] pipefd, int flags);

    [DllImport("libc", EntryPoint = "read", SetLastError = true)]
    private static extern nint NativeRead(int fd, out byte buf, nuint count);

    [DllImport("libc", EntryPoint = "write", SetLastError = true)]
    private static extern nint NativeWrite(int fd, nint buf, nuint count);

    [DllImport("libsvl_icache.so", EntryPoint = "svl_clear_icache", CallingConvention = CallingConvention.Cdecl)]
    private static extern void NativeClearICache(nint start, nuint len);

    private static readonly object InitGate = new();
    private static bool _installed;

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining |
        System.Runtime.CompilerServices.MethodImplOptions.NoOptimization)]
    private static int IflagsProbe(int value) => value + 1;

    public static void EnsureInstalled(Action<string> record)
    {
        if (IflagsProbe(0) != 1) throw new InvalidOperationException("Iflags probe mismatch.");
        var probe = typeof(SvlAndroidMonoModSystem).GetMethod(
            nameof(IflagsProbe),
            BindingFlags.Static | BindingFlags.NonPublic)!;
        System.Runtime.CompilerServices.RuntimeHelpers.PrepareMethod(probe.MethodHandle);
        EnsureInstalled(probe, record);
    }

    public static void EnsureInstalled(MethodInfo probeMethod, Action<string> record)
    {
        lock (InitGate)
        {
            if (_installed) return;

            if (RuntimeInformation.ProcessArchitecture != Architecture.Arm64 ||
                !System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeCompiled)
                throw new PlatformNotSupportedException("PC SMAPI 的 Harmony 需要 ARM64 Mono JIT，无法使用解释器或纯 AOT 运行。");

            var flagsVerified = false;
            var handlePtr = probeMethod.MethodHandle.Value;
            if (handlePtr != IntPtr.Zero)
            {
                var iflags = unchecked((ushort)Marshal.ReadInt16(handlePtr, 2));
                flagsVerified = (iflags & 0x0048) == 0x0048;
                record($"A7 MonoMethod iflags@+2=0x{iflags:x4}; verified={flagsVerified}");
            }
            else
            {
                record("A7 MonoMethod handle is zero; DisableInlining write disabled");
            }

            // Android .NET 10 Mono 不对 Cecil 生成的动态程序集执行 [IgnoresAccessChecksTo]，
            // 切换为 DynamicMethod 生成器后，skipVisibility 可让 Harmony 补丁访问游戏私有成员。
            MonoMod.Switches.SetSwitchValue("DMDType", "dynamicmethod");
            record("A7 MonoMod DMDType=dynamicmethod (skipVisibility)");

            var sys = new SvlAndroidMonoModSystem();
            var arch = PlatformTriple.CreateCurrentArchitecture(sys);
            var innerRt = PlatformTriple.CreateCurrentRuntime(sys, arch);
            var rt = new SvlAndroidMonoRuntime(innerRt, flagsVerified, record);
            PlatformTriple.SetPlatformTriple(new PlatformTriple(arch, sys, rt));
            _installed = true;
            record($"A7 PlatformTriple installed (arch={arch.GetType().Name}, sys={sys.GetType().Name}, rt={innerRt.GetType().Name})");
        }
    }

    private sealed class MmapPagedMemoryAllocator : PagedMemoryAllocator
    {
        private static readonly int PipeReadFd;
        private static readonly int PipeWriteFd;
        private bool _canTestPageAllocation = true;

        static MmapPagedMemoryAllocator()
        {
            var pipefd = new int[2];
            if (NativePipe2(pipefd, OCloexec) == -1)
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Failed to create pipe for page probes.");
            PipeReadFd = pipefd[0];
            PipeWriteFd = pipefd[1];
        }

        public MmapPagedMemoryAllocator(nint pageSize) : base(pageSize) { }

        private sealed class SyscallNotImplementedException : Exception { }

        public static bool PageAllocated(nint page)
        {
            if (NativeMincore(page, 1, out _) == -1)
            {
                var errno = Marshal.GetLastPInvokeError();
                if (errno == 12) return false; // ENOMEM
                if (errno == 38) throw new SyscallNotImplementedException(); // ENOSYS
                throw new NotImplementedException($"mincore(2) errno={errno}");
            }
            return true;
        }

        public static bool PageReadable(nint page)
        {
            if (NativeWrite(PipeWriteFd, page, 1) == -1)
            {
                var errno = Marshal.GetLastPInvokeError();
                if (errno == 14) return false; // EFAULT
                throw new NotImplementedException($"write(2) errno={errno}");
            }
            if (NativeRead(PipeReadFd, out _, 1) == -1)
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Failed to drain page probe pipe.");
            return true;
        }

        protected override bool TryAllocateNewPage(AllocationRequest request, [MaybeNullWhen(false)] out IAllocatedMemory allocated)
        {
            var prot = ProtRead | ProtWrite | (request.Executable ? ProtExec : ProtNone);
            var mmapPtr = NativeMmap(0, (nuint)PageSize, prot, MapPrivate | MapAnonymous, -1, 0);
            if (mmapPtr is 0 or -1)
            {
                allocated = null;
                return false;
            }
            var page = new Page(this, mmapPtr, (uint)PageSize, request.Executable);
            InsertAllocatedPage(page);
            if (!page.TryAllocate((uint)request.Size, (uint)request.Alignment, out var pageAlloc))
            {
                RegisterForCleanup(page);
                allocated = null;
                return false;
            }
            allocated = pageAlloc;
            return true;
        }

        protected override bool TryAllocateNewPage(
            PositionedAllocationRequest request,
            nint targetPage, nint lowPageBound, nint highPageBound,
            [MaybeNullWhen(false)] out IAllocatedMemory allocated)
        {
            if (!_canTestPageAllocation)
            {
                allocated = null;
                return false;
            }

            var prot = ProtRead | ProtWrite | (request.Base.Executable ? ProtExec : ProtNone);
            var numPages = request.Base.Size / PageSize + 1;
            var low = targetPage - PageSize;
            var high = targetPage;
            nint ptr = -1;

            try
            {
                while (low >= lowPageBound || high <= highPageBound)
                {
                    if (high <= highPageBound)
                    {
                        var highOk = true;
                        for (nint i = 0; i < numPages; i++)
                        {
                            if (PageAllocated(high + PageSize * i))
                            {
                                high += PageSize;
                                highOk = false;
                                break;
                            }
                        }
                        if (highOk) { ptr = high; break; }
                    }
                    if (low >= lowPageBound)
                    {
                        var lowOk = true;
                        for (nint i = 0; i < numPages; i++)
                        {
                            if (PageAllocated(low + PageSize * i))
                            {
                                low -= PageSize;
                                lowOk = false;
                                break;
                            }
                        }
                        if (lowOk) { ptr = low; break; }
                    }
                }
            }
            catch (SyscallNotImplementedException)
            {
                _canTestPageAllocation = false;
                allocated = null;
                return false;
            }

            if (ptr == -1)
            {
                allocated = null;
                return false;
            }

            var mmapPtr = NativeMmap(ptr, (nuint)PageSize, prot, MapPrivate | MapAnonymous | MapFixedNoReplace, -1, 0);
            if (mmapPtr is 0 or -1)
            {
                allocated = null;
                return false;
            }

            var page = new Page(this, mmapPtr, (uint)PageSize, request.Base.Executable);
            InsertAllocatedPage(page);
            if (!page.TryAllocate((uint)request.Base.Size, (uint)request.Base.Alignment, out var pageAlloc))
            {
                RegisterForCleanup(page);
                allocated = null;
                return false;
            }
            if (pageAlloc.BaseAddress < request.LowBound || pageAlloc.BaseAddress + pageAlloc.Size >= request.HighBound)
            {
                pageAlloc.Dispose();
                allocated = null;
                return false;
            }
            allocated = pageAlloc;
            return true;
        }

        protected override bool TryFreePage(Page page, [NotNullWhen(false)] out string? errorMsg)
        {
            if (NativeMunmap(page.BaseAddr, page.Size) != 0)
            {
                errorMsg = new Win32Exception(Marshal.GetLastPInvokeError()).Message;
                return false;
            }
            errorMsg = null;
            return true;
        }
    }

    private readonly MmapPagedMemoryAllocator _allocator;
    private readonly nint _pageSize;

    private SvlAndroidMonoModSystem()
    {
        _pageSize = System.Environment.SystemPageSize;
        _allocator = new MmapPagedMemoryAllocator(_pageSize);
        DefaultAbi = new Abi(
            new[] { SpecialArgumentKind.ThisPointer, SpecialArgumentKind.UserArguments },
            static (_, _) => TypeClassification.InRegister,
            ReturnsReturnBuffer: true);
    }

    public OSKind Target => OSKind.Android;
    public SystemFeature Features => SystemFeature.RWXPages | SystemFeature.RXPages;
    public Abi? DefaultAbi { get; }
    public IMemoryAllocator MemoryAllocator => _allocator;
    public INativeExceptionHelper? NativeExceptionHelper => null;

    public IEnumerable<LoadedModule> EnumerateLoadedModules() => Array.Empty<LoadedModule>();

    public IEnumerable<string?> EnumerateLoadedModuleFiles()
    {
        foreach (ProcessModule module in Process.GetCurrentProcess().Modules)
            yield return module.FileName;
    }

    public nint GetSizeOfReadableMemory(IntPtr start, nint guess)
    {
        var currentPage = _allocator.RoundDownToPageBoundary(start);
        if (!MmapPagedMemoryAllocator.PageReadable(currentPage)) return 0;
        currentPage += _pageSize;
        var known = currentPage - start;
        while (known < guess)
        {
            if (!MmapPagedMemoryAllocator.PageReadable(currentPage)) return known;
            known += _pageSize;
            currentPage += _pageSize;
        }
        return known;
    }

    public void PatchData(PatchTargetKind patchKind, IntPtr patchTarget, ReadOnlySpan<byte> data, Span<byte> backup)
    {
        if (data.Length == 0) return;

        if (backup.Length > 0)
        {
            var copyLen = Math.Min(backup.Length, data.Length);
            var orig = new byte[copyLen];
            Marshal.Copy(patchTarget, orig, 0, copyLen);
            orig.AsSpan().CopyTo(backup);
        }

        var pageMask = (ulong)(_pageSize - 1);
        var startAddr = (nint)((ulong)(long)patchTarget & ~pageMask);
        var endAddr = (nint)(((ulong)(long)patchTarget + (ulong)(uint)data.Length + pageMask) & ~pageMask);
        var protectLen = (nuint)(long)(endAddr - startAddr);
        var prot = ProtRead | ProtWrite | (patchKind == PatchTargetKind.Executable ? ProtExec : ProtNone);
        if (NativeMprotect(startAddr, protectLen, prot) != 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "mprotect failed during PatchData.");

        Marshal.Copy(data.ToArray(), 0, patchTarget, data.Length);
        if (patchKind == PatchTargetKind.Executable)
            NativeClearICache(patchTarget, (nuint)data.Length);
    }

    public IntPtr GetNativeJitHookConfig(int runtimeMajMin) =>
        throw new NotSupportedException("Mono does not use CoreCLR JIT hook.");

    private sealed class SvlAndroidMonoRuntime : IRuntime
    {
        private const BindingFlags AllInst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private static readonly MethodInfo? DynamicMethodCreate =
            typeof(DynamicMethod).GetMethod("CreateDynMethod", AllInst);
        private static readonly FieldInfo? DynamicMethodHandleField =
            typeof(DynamicMethod).GetField("_mhandle", AllInst) ??
            typeof(DynamicMethod).GetField("mhandle", AllInst);

        private readonly IRuntime _inner;
        private readonly bool _iflagsVerified;
        private readonly Action<string> _record;
        private bool _warnedIflags;
        private readonly ConcurrentDictionary<MethodBase, PrivateMethodPin> _pinnedMethods = new();
        private readonly ConcurrentDictionary<RuntimeMethodHandle, PrivateMethodPin> _pinnedHandles = new();

        public SvlAndroidMonoRuntime(IRuntime inner, bool iflagsVerified, Action<string> record)
        {
            _inner = inner;
            _iflagsVerified = iflagsVerified;
            _record = record;
        }

        public RuntimeKind Target => _inner.Target;
        public RuntimeFeature Features => _inner.Features;
        public Abi Abi => _inner.Abi;

        public event OnMethodCompiledCallback? OnMethodCompiled
        {
            add => _inner.OnMethodCompiled += value;
            remove => _inner.OnMethodCompiled -= value;
        }

        public bool RequiresGenericContext(MethodBase method) => _inner.RequiresGenericContext(method);

        public RuntimeMethodHandle GetMethodHandle(MethodBase method)
        {
            if (method is DynamicMethod)
            {
                DynamicMethodCreate?.Invoke(method, null);
                if (DynamicMethodHandleField?.GetValue(method) is RuntimeMethodHandle rmh && rmh.Value != IntPtr.Zero)
                    return rmh;
            }
            return method.MethodHandle;
        }

        public void DisableInlining(MethodBase method)
        {
            if (!_iflagsVerified)
            {
                if (!_warnedIflags)
                {
                    _warnedIflags = true;
                    _record("A7 DisableInlining skipped: MonoMethod iflags offset unverified");
                }
                return;
            }
            var handle = GetMethodHandle(method);
            if (handle.Value == IntPtr.Zero) return;
            var current = Marshal.ReadInt16(handle.Value, 2);
            Marshal.WriteInt16(handle.Value, 2, (short)(current | 0x0008));
        }

        public IDisposable? PinMethodIfNeeded(MethodBase method)
        {
            method = GetIdentifiable(method);
            var pin = _pinnedMethods.GetOrAdd(method, m =>
            {
                var entry = new PrivateMethodPin(this, m, GetMethodHandle(m));
                _pinnedHandles[entry.Handle] = entry;
                DisableInlining(m);
                return entry;
            });
            Interlocked.Increment(ref pin.Count);
            return new PinHandle(pin);
        }

        public MethodBase GetIdentifiable(MethodBase method) =>
            _pinnedHandles.TryGetValue(GetMethodHandle(method), out var pin) ? pin.Method : method;

        public IntPtr GetMethodEntryPoint(MethodBase method)
        {
            if (_pinnedMethods.TryGetValue(method, out var pin))
                return pin.Handle.GetFunctionPointer();
            return GetMethodHandle(method).GetFunctionPointer();
        }

        public void Compile(MethodBase method) => _ = GetMethodHandle(method).GetFunctionPointer();

        private void UnpinOnce(PrivateMethodPin pin)
        {
            if (Interlocked.Decrement(ref pin.Count) <= 0)
            {
                _pinnedMethods.TryRemove(pin.Method, out _);
                _pinnedHandles.TryRemove(pin.Handle, out _);
            }
        }

        private sealed class PrivateMethodPin(SvlAndroidMonoRuntime owner, MethodBase method, RuntimeMethodHandle handle)
        {
            public readonly SvlAndroidMonoRuntime Owner = owner;
            public readonly MethodBase Method = method;
            public readonly RuntimeMethodHandle Handle = handle;
            public int Count;
        }

        private sealed class PinHandle(PrivateMethodPin pin) : IDisposable
        {
            private int _disposed;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                    pin.Owner.UnpinOnce(pin);
            }
        }
    }
}
#endif
