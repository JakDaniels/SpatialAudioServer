// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Gst;

namespace SpatialAudioServer.Media;

/// <summary>What a <see cref="NativeProbes.AddDataProbe"/> callback is given: the buffer's bytes, valid only during the call.</summary>
public delegate void BufferDataCallback(ReadOnlySpan<byte> data);

/// <summary>
/// Pad probes that run on every buffer, installed with raw <c>gst_pad_add_probe</c> rather than through the binding.
/// The binding's probe trampoline looks the pad up as a wrapper on every call, and every wrapper lookup also runs
/// GstSharp.Net's queue of pending releases: so the final unref of whatever the garbage collector had just let go
/// (a departed connection's WebRTC and DTLS objects) ran on a streaming thread, inside another connection's probe,
/// and on GStreamer 1.24 finalising them there crashed (#33). These callbacks touch no wrapper: they get the
/// buffer's bytes (mapped with raw calls) or nothing at all.
/// </summary>
/// <remarks>
/// For probes on every buffer only. One-shot probes (removed after their first call) and idle probes stay with the
/// binding: they run rarely, and <see cref="GstRuntime"/> keeps the release queue nearly empty meanwhile.
/// </remarks>
public static unsafe class NativeProbes
{
    private const int ProbeOk = 1; // GST_PAD_PROBE_OK
    private const int ProbeDrop = 0; // GST_PAD_PROBE_DROP
    private const uint MapRead = 1; // GST_MAP_READ

    private static readonly Api? Functions = Load();

    /// <summary>Calls <paramref name="onBuffer"/> for each buffer (and buffer list, if in <paramref name="mask"/>); passes them on.</summary>
    public static void AddActivityProbe(Pad pad, PadProbeType mask, Action onBuffer) =>
        Add(pad, mask, new Probe(onBuffer, null, Drop: false));

    /// <summary>Calls <paramref name="onData"/> with each buffer's bytes; passes it on.</summary>
    public static void AddDataProbe(Pad pad, BufferDataCallback onData) =>
        Add(pad, PadProbeType.Buffer, new Probe(null, onData, Drop: false));

    /// <summary>Drops every buffer (and buffer list, if in <paramref name="mask"/>).</summary>
    public static void AddDropProbe(Pad pad, PadProbeType mask) => Add(pad, mask, new Probe(null, null, Drop: true));

    private static void Add(Pad pad, PadProbeType mask, Probe probe)
    {
        var f = Functions ?? throw new InvalidOperationException("GStreamer's pad probe functions are not available.");
        var handle = GCHandle.Alloc(probe);
        f.AddProbe(pad.Handle, (uint)mask, &OnProbe, GCHandle.ToIntPtr(handle), &OnDestroy);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnProbe(nint pad, nint info, nint userData)
    {
        try
        {
            var probe = (Probe)GCHandle.FromIntPtr(userData).Target!;
            if (probe.Drop)
            {
                return ProbeDrop;
            }
            probe.OnBuffer?.Invoke();
            if (probe.OnData is { } onData && Functions is { } f && f.GetBuffer(info) is var buffer and not 0)
            {
                MapInfo map;
                if (f.Map(buffer, &map, MapRead) != 0)
                {
                    try
                    {
                        onData(new ReadOnlySpan<byte>((void*)map.Data, checked((int)map.Size)));
                    }
                    finally
                    {
                        f.Unmap(buffer, &map);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Gst.Interop.ExceptionTrap.Report(ex);
        }
        return ProbeOk;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnDestroy(nint userData) => GCHandle.FromIntPtr(userData).Free();

    private sealed record Probe(Action? OnBuffer, BufferDataCallback? OnData, bool Drop);

    /// <summary>GstMapInfo.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct MapInfo
    {
        public nint Memory;
        public uint Flags;
        public nint Data;
        public nuint Size;
        public nuint MaxSize;
        public fixed long UserData[4];
        public fixed long Reserved[4];
    }

    private static Api? Load()
    {
        foreach (var library in new[] { "libgstreamer-1.0.so.0", "gstreamer-1.0-0.dll", "libgstreamer-1.0.0.dylib" })
        {
            if (NativeLibrary.TryLoad(library, out var handle))
            {
                return new Api(handle);
            }
        }
        return null;
    }

    private sealed class Api(nint lib)
    {
        // The return value (a gulong: 32 bits on Windows) is not used.
        public readonly delegate* unmanaged[Cdecl]<nint, uint, delegate* unmanaged[Cdecl]<nint, nint, nint, int>, nint,
            delegate* unmanaged[Cdecl]<nint, void>, nuint> AddProbe =
            (delegate* unmanaged[Cdecl]<nint, uint, delegate* unmanaged[Cdecl]<nint, nint, nint, int>, nint,
                delegate* unmanaged[Cdecl]<nint, void>, nuint>)NativeLibrary.GetExport(lib, "gst_pad_add_probe");
        public readonly delegate* unmanaged[Cdecl]<nint, nint> GetBuffer =
            (delegate* unmanaged[Cdecl]<nint, nint>)NativeLibrary.GetExport(lib, "gst_pad_probe_info_get_buffer");
        public readonly delegate* unmanaged[Cdecl]<nint, MapInfo*, uint, int> Map =
            (delegate* unmanaged[Cdecl]<nint, MapInfo*, uint, int>)NativeLibrary.GetExport(lib, "gst_buffer_map");
        public readonly delegate* unmanaged[Cdecl]<nint, MapInfo*, void> Unmap =
            (delegate* unmanaged[Cdecl]<nint, MapInfo*, void>)NativeLibrary.GetExport(lib, "gst_buffer_unmap");
    }
}
