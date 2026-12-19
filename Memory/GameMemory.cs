// <copyright file="GameMemory.cs" company="yokkenUA">
// Copyright (c) yokkenUA. All rights reserved.
// </copyright>

namespace McpBridge.Memory
{
    using System;
    using System.Collections.Generic;
    using System.Runtime.InteropServices;
    using System.Text;
    using GameHelper;
    using ProcessMemoryUtilities.Managed;
    using ProcessMemoryUtilities.Native;

    /// <summary>
    ///     Raw read-only access to the attached game process. GameHelper keeps its own handle
    ///     internal, so the bridge opens a separate read-only handle for the same PID — the same
    ///     pattern the Atlas plugin already uses. Everything here is safe to call off the render thread.
    /// </summary>
    internal static class GameMemory
    {
        private const uint MemCommit = 0x1000;
        private const uint MemPrivate = 0x20000;
        private const uint ProcessQueryInformation = 0x0400;
        private const uint ProcessVmRead = 0x0010;
        private const uint ProcessQueryLimitedInformation = 0x1000;

        private static readonly object Sync = new();
        private static IntPtr handle = IntPtr.Zero;
        private static uint handlePid;

        private delegate void ScanChunk(IntPtr regionBase, byte[] buffer, int read, List<IntPtr> results, long[] total);

        /// <summary>Gets the PID GameHelper is attached to (0 when detached).</summary>
        public static uint Pid => Core.Process.Pid;

        /// <summary>Gets a value indicating whether the game process is reachable.</summary>
        public static bool Attached => Core.Process.Pid != 0 && EnsureHandle() != IntPtr.Zero;

        /// <summary>Reads one blittable value.</summary>
        public static bool TryRead<T>(IntPtr address, out T value)
            where T : unmanaged
        {
            value = default;
            if (address == IntPtr.Zero)
            {
                return false;
            }

            var h = EnsureHandle();
            if (h == IntPtr.Zero)
            {
                return false;
            }

            T result = default;
            if (!NativeWrapper.ReadProcessMemory(h, address, ref result))
            {
                return false;
            }

            value = result;
            return true;
        }

        /// <summary>Reads a byte block; null when the read fails.</summary>
        public static byte[] ReadBytes(IntPtr address, int length)
        {
            if (address == IntPtr.Zero || length <= 0)
            {
                return null;
            }

            var h = EnsureHandle();
            if (h == IntPtr.Zero)
            {
                return null;
            }

            var buffer = new byte[length];
            if (!NativeWrapper.ReadProcessMemoryArray(h, address, buffer, out var read) || read <= 0)
            {
                return null;
            }

            if (read == length)
            {
                return buffer;
            }

            var trimmed = new byte[read];
            Array.Copy(buffer, trimmed, read);
            return trimmed;
        }

        /// <summary>Reads an MSVC std::wstring (SSO: inline up to 7 chars, otherwise a pointer).</summary>
        public static string ReadStdWString(IntPtr address)
        {
            if (!TryRead<long>(address + 0x10, out var length) || length < 0 || length > 0x10000)
            {
                return null;
            }

            if (length == 0)
            {
                return string.Empty;
            }

            if (length < 8)
            {
                var inline = ReadBytes(address, (int)length * 2);
                return inline == null ? null : Encoding.Unicode.GetString(inline);
            }

            if (!TryRead<IntPtr>(address, out var ptr) || ptr == IntPtr.Zero)
            {
                return null;
            }

            var bytes = ReadBytes(ptr, (int)length * 2);
            return bytes == null ? null : Encoding.Unicode.GetString(bytes);
        }

        /// <summary>Reads a null-terminated string (utf16 or utf8).</summary>
        public static string ReadNullTerminated(IntPtr address, bool utf16, int maxChars)
        {
            var charSize = utf16 ? 2 : 1;
            var bytes = ReadBytes(address, Math.Max(1, maxChars) * charSize);
            if (bytes == null)
            {
                return null;
            }

            for (var i = 0; i + charSize <= bytes.Length; i += charSize)
            {
                var isNull = utf16 ? bytes[i] == 0 && bytes[i + 1] == 0 : bytes[i] == 0;
                if (isNull)
                {
                    return utf16 ? Encoding.Unicode.GetString(bytes, 0, i) : Encoding.UTF8.GetString(bytes, 0, i);
                }
            }

            return utf16 ? Encoding.Unicode.GetString(bytes) : Encoding.UTF8.GetString(bytes);
        }

        /// <summary>Pointer back-search: 8-byte-aligned fields equal to the target address.</summary>
        public static ScanResult FindPointersTo(IntPtr target, int maxResults, int budgetMs, long rangeStart = 0, long rangeEnd = 0)
        {
            var value = (long)target;
            return ScanRegions(
                budgetMs,
                rangeStart,
                rangeEnd,
                (regionBase, buffer, read, results, total) =>
                {
                    for (var i = 0; i + 8 <= read; i += 8)
                    {
                        if (BitConverter.ToInt64(buffer, i) != value)
                        {
                            continue;
                        }

                        total[0]++;
                        if (results.Count < maxResults)
                        {
                            results.Add(regionBase + i);
                        }
                    }
                });
        }

        /// <summary>Heap scan for a UTF-16 substring.</summary>
        public static ScanResult FindString(string text, int maxResults, int budgetMs, long rangeStart = 0, long rangeEnd = 0)
        {
            var needle = Encoding.Unicode.GetBytes(text);
            if (needle.Length == 0)
            {
                return new ScanResult();
            }

            return ScanRegions(
                budgetMs,
                rangeStart,
                rangeEnd,
                (regionBase, buffer, read, results, total) =>
                {
                    // Vectorised search: comparing byte-by-byte at every even offset is far too
                    // slow to cross a multi-gigabyte address space within any sane budget.
                    var haystack = buffer.AsSpan(0, read);
                    var position = 0;
                    while (position <= read - needle.Length)
                    {
                        var found = haystack.Slice(position).IndexOf(needle.AsSpan());
                        if (found < 0)
                        {
                            break;
                        }

                        var at = position + found;

                        // UTF-16 payloads are 2-byte aligned; region bases are page aligned.
                        if ((at & 1) == 0)
                        {
                            total[0]++;
                            if (results.Count < maxResults)
                            {
                                results.Add(regionBase + at);
                            }
                        }

                        position = at + 2;
                    }
                });
        }

        /// <summary>
        ///     Heap scan for a byte pattern: hex bytes separated by spaces, "??" = wildcard
        ///     (e.g. "96 6A ?? 00 36 00"). Hits are reported only at offsets that are a multiple
        ///     of <paramref name="alignment"/>. A match that straddles a 1 MB read chunk is missed.
        /// </summary>
        public static ScanResult FindBytes(string pattern, int alignment, int maxResults, int budgetMs, long rangeStart = 0, long rangeEnd = 0)
        {
            var tokens = (pattern ?? string.Empty).Split(new[] { ' ', ',', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            var bytes = new byte[tokens.Length];
            var mask = new bool[tokens.Length];
            for (var i = 0; i < tokens.Length; i++)
            {
                var t = tokens[i];
                if (t == "?" || t == "??")
                {
                    continue;
                }

                bytes[i] = Convert.ToByte(t, 16);
                mask[i] = true;
            }

            // Anchor on the longest literal run so IndexOf (vectorised) does the heavy lifting.
            int anchorStart = -1, anchorLen = 0;
            for (var i = 0; i < mask.Length;)
            {
                if (!mask[i])
                {
                    i++;
                    continue;
                }

                var j = i;
                while (j < mask.Length && mask[j])
                {
                    j++;
                }

                if (j - i > anchorLen)
                {
                    anchorStart = i;
                    anchorLen = j - i;
                }

                i = j;
            }

            if (anchorLen == 0)
            {
                throw new ArgumentException("pattern needs at least one non-wildcard byte");
            }

            var anchor = bytes.AsSpan(anchorStart, anchorLen).ToArray();
            var align = Math.Max(1, alignment);
            return ScanRegions(
                budgetMs,
                rangeStart,
                rangeEnd,
                (regionBase, buffer, read, results, total) =>
                {
                    var haystack = buffer.AsSpan(0, read);
                    var position = anchorStart;
                    while (position <= read - (bytes.Length - anchorStart))
                    {
                        var found = haystack.Slice(position).IndexOf(anchor);
                        if (found < 0)
                        {
                            break;
                        }

                        var at = position + found - anchorStart;
                        position += found + 1;
                        if (at < 0 || at + bytes.Length > read || ((long)regionBase + at) % align != 0)
                        {
                            continue;
                        }

                        var ok = true;
                        for (var k = 0; k < bytes.Length; k++)
                        {
                            if (mask[k] && buffer[at + k] != bytes[k])
                            {
                                ok = false;
                                break;
                            }
                        }

                        if (!ok)
                        {
                            continue;
                        }

                        total[0]++;
                        if (results.Count < maxResults)
                        {
                            results.Add(regionBase + at);
                        }
                    }
                });
        }

        /// <summary>Drops the cached handle (plugin disabled / game restarted).</summary>
        public static void Reset()
        {
            lock (Sync)
            {
                if (handle != IntPtr.Zero)
                {
                    NativeWrapper.CloseHandle(handle);
                    handle = IntPtr.Zero;
                }

                handlePid = 0;
            }
        }

        private static IntPtr EnsureHandle()
        {
            var pid = Core.Process.Pid;
            if (pid == 0)
            {
                Reset();
                return IntPtr.Zero;
            }

            lock (Sync)
            {
                if (handle != IntPtr.Zero && handlePid == pid)
                {
                    return handle;
                }

                if (handle != IntPtr.Zero)
                {
                    NativeWrapper.CloseHandle(handle);
                    handle = IntPtr.Zero;
                }

                // PROCESS_VM_READ alone is enough for ReadProcessMemory but NOT for VirtualQueryEx,
                // which also needs PROCESS_QUERY_INFORMATION — without it every heap scan walks
                // zero regions and looks like "no matches".
                handle = OpenProcess(ProcessVmRead | ProcessQueryInformation, false, (int)pid);
                if (handle == IntPtr.Zero)
                {
                    handle = OpenProcess(ProcessVmRead | ProcessQueryLimitedInformation, false, (int)pid);
                }

                handlePid = handle == IntPtr.Zero ? 0 : pid;
                return handle;
            }
        }

        private static ScanResult ScanRegions(int budgetMs, long rangeStart, long rangeEnd, ScanChunk chunk)
        {
            var outcome = new ScanResult();
            var h = EnsureHandle();
            if (h == IntPtr.Zero)
            {
                return outcome;
            }

            var results = new List<IntPtr>();
            var total = new long[1];
            var started = Environment.TickCount64;
            var buffer = new byte[1 << 20];
            var address = (IntPtr)Math.Max(0, rangeStart);
            var firstQuery = true;
            var hasEnd = rangeEnd > 0;

            while (true)
            {
                if (VirtualQueryEx(h, address, out var info, (IntPtr)Marshal.SizeOf<MemoryBasicInformation>()) == IntPtr.Zero)
                {
                    // A failure on the very first query means the walk never started (usually a
                    // handle without PROCESS_QUERY_INFORMATION) — report it instead of pretending
                    // the scan found nothing.
                    if (firstQuery)
                    {
                        throw new InvalidOperationException(
                            $"VirtualQueryEx failed at the start of the scan (win32 error {Marshal.GetLastWin32Error()})");
                    }

                    break;
                }

                firstQuery = false;

                var regionSize = (long)info.RegionSize;
                if (regionSize <= 0)
                {
                    break;
                }

                var next = (IntPtr)((long)info.BaseAddress + regionSize);
                if ((long)next <= (long)address)
                {
                    break;
                }

                address = next;

                if (hasEnd && (long)info.BaseAddress > rangeEnd)
                {
                    break;
                }

                if (hasEnd && (long)info.BaseAddress + regionSize < rangeStart)
                {
                    continue;
                }

                if (info.State != MemCommit || (info.Type & MemPrivate) == 0 || !IsReadable(info.Protect))
                {
                    continue;
                }

                outcome.RegionsScanned++;

                // Clip to the requested window: a region that merely overlaps it must not be
                // scanned in full, or hits are reported outside the range the caller asked for.
                var scanFrom = 0L;
                var scanTo = regionSize;
                if (rangeStart > 0)
                {
                    scanFrom = Math.Max(0, rangeStart - (long)info.BaseAddress);
                }

                if (hasEnd)
                {
                    scanTo = Math.Min(regionSize, rangeEnd - (long)info.BaseAddress + 1);
                }

                if (scanFrom >= scanTo)
                {
                    continue;
                }

                var offset = scanFrom;
                while (offset < scanTo)
                {
                    var toRead = (int)Math.Min(buffer.Length, scanTo - offset);
                    var regionBase = (IntPtr)((long)info.BaseAddress + offset);

                    // ReadProcessMemory fails outright when the requested range runs past the
                    // region, so the tail chunk (and every region below the buffer size) needs a
                    // buffer of exactly the right length.
                    var target = toRead == buffer.Length ? buffer : new byte[toRead];
                    if (NativeWrapper.ReadProcessMemoryArray(h, regionBase, target, out var read) && read > 0)
                    {
                        chunk(regionBase, target, (int)Math.Min((long)read, toRead), results, total);
                    }

                    offset += toRead;
                    outcome.BytesScanned += toRead;
                }

                if (Environment.TickCount64 - started > budgetMs)
                {
                    outcome.TimedOut = true;
                    break;
                }
            }

            outcome.Addresses = results;
            outcome.TotalMatches = total[0];
            return outcome;
        }

        private static bool IsReadable(uint protect)
        {
            const uint PageNoAccess = 0x01;
            const uint PageReadOnly = 0x02;
            const uint PageReadWrite = 0x04;
            const uint PageWriteCopy = 0x08;
            const uint PageExecuteRead = 0x20;
            const uint PageExecuteReadWrite = 0x40;
            const uint PageExecuteWriteCopy = 0x80;
            const uint PageGuard = 0x100;

            if ((protect & PageGuard) != 0 || (protect & PageNoAccess) != 0)
            {
                return false;
            }

            // Anything readable counts: read-only and copy-on-write pages hold plenty of the
            // strings and tables worth finding, and excluding them silently halves the search.
            var baseProtect = protect & 0xFF;
            return baseProtect == PageReadOnly || baseProtect == PageReadWrite ||
                   baseProtect == PageWriteCopy || baseProtect == PageExecuteRead ||
                   baseProtect == PageExecuteReadWrite || baseProtect == PageExecuteWriteCopy;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr VirtualQueryEx(IntPtr hProcess, IntPtr lpAddress, out MemoryBasicInformation lpBuffer, IntPtr dwLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, int dwProcessId);

        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryBasicInformation
        {
            public IntPtr BaseAddress;
            public IntPtr AllocationBase;
            public uint AllocationProtect;
            public int Alignment1;
            public IntPtr RegionSize;
            public uint State;
            public uint Protect;
            public uint Type;
            public int Alignment2;
        }

        /// <summary>Result of a heap scan.</summary>
        internal sealed class ScanResult
        {
            public List<IntPtr> Addresses { get; set; } = new();

            public long TotalMatches { get; set; }

            public bool TimedOut { get; set; }

            public long RegionsScanned { get; set; }

            public long BytesScanned { get; set; }
        }
    }
}
