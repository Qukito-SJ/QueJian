using System.Runtime.InteropServices;
using System.Text;

namespace QueJian.Native;

internal static class LibMpv
{
    private const string DllName = "libmpv-2.dll";

    public const int MPV_FORMAT_NONE = 0;
    public const int MPV_FORMAT_STRING = 1;
    public const int MPV_FORMAT_FLAG = 3;
    public const int MPV_FORMAT_INT64 = 4;
    public const int MPV_FORMAT_DOUBLE = 5;
    public const int MPV_FORMAT_NODE_ARRAY = 7;
    public const int MPV_FORMAT_NODE_MAP = 8;

    // Render Context API (for multi-track GPU-composited WPF preview without HwndHost airspace)
    public const int MPV_RENDER_PARAM_INVALID = 0;
    public const int MPV_RENDER_PARAM_API_TYPE = 1;
    public const int MPV_RENDER_PARAM_BLOCK_FOR_TARGET_TIME = 14;
    public const int MPV_RENDER_PARAM_SW_SIZE = 17;
    public const int MPV_RENDER_PARAM_SW_FORMAT = 18;
    public const int MPV_RENDER_PARAM_SW_STRIDE = 19;
    public const int MPV_RENDER_PARAM_SW_POINTER = 20;
    public const ulong MPV_RENDER_UPDATE_FRAME = 1;

    [StructLayout(LayoutKind.Sequential)]
    public struct MpvRenderParam
    {
        public int Type;
        private int _padding;
        public IntPtr Data;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void MpvRenderUpdateCallback(IntPtr cbCtx);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_render_context_create(out IntPtr res, IntPtr mpv, MpvRenderParam[] parameters);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void mpv_render_context_set_update_callback(IntPtr ctx, MpvRenderUpdateCallback? callback, IntPtr cbCtx);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern ulong mpv_render_context_update(IntPtr ctx);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_render_context_render(IntPtr ctx, MpvRenderParam[] parameters);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void mpv_render_context_free(IntPtr ctx);

    [StructLayout(LayoutKind.Sequential)]
    public struct MpvNode
    {
        public long Value; // union: ptr / flag / int64 / double bits
        public int Format;
        private int _padding;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MpvNodeList
    {
        public int Num;
        private int _padding;
        public IntPtr Values; // MpvNode*
        public IntPtr Keys;   // char**
    }

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_command_node(IntPtr ctx, ref MpvNode args, out MpvNode result);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void mpv_free_node_contents(ref MpvNode node);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr mpv_create();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_initialize(IntPtr ctx);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void mpv_terminate_destroy(IntPtr ctx);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_command(IntPtr ctx, IntPtr[] args);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_set_option_string(IntPtr ctx, IntPtr name, IntPtr data);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_set_property_string(IntPtr ctx, IntPtr name, IntPtr data);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr mpv_get_property_string(IntPtr ctx, IntPtr name);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_set_property(IntPtr ctx, IntPtr name, int format, IntPtr data);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int mpv_get_property(IntPtr ctx, IntPtr name, int format, IntPtr data);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void mpv_free(IntPtr data);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr mpv_error_string(int error);

    public static IntPtr ToUtf8Ptr(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value + "\0");
        var ptr = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, ptr, bytes.Length);
        return ptr;
    }

    public static string? FromUtf8Ptr(IntPtr ptr)
    {
        if (ptr == IntPtr.Zero) return null;
        int len = 0;
        while (Marshal.ReadByte(ptr, len) != 0) len++;
        if (len == 0) return string.Empty;
        var bytes = new byte[len];
        Marshal.Copy(ptr, bytes, 0, len);
        return Encoding.UTF8.GetString(bytes);
    }

    public static string ErrorString(int code)
    {
        var ptr = mpv_error_string(code);
        return FromUtf8Ptr(ptr) ?? $"MPV Error {code}";
    }

    public static int SetOptionString(IntPtr ctx, string name, string value)
    {
        var pName = ToUtf8Ptr(name);
        var pVal = ToUtf8Ptr(value);
        try { return mpv_set_option_string(ctx, pName, pVal); }
        finally
        {
            Marshal.FreeHGlobal(pName);
            Marshal.FreeHGlobal(pVal);
        }
    }

    public static int SetPropertyString(IntPtr ctx, string name, string value)
    {
        var pName = ToUtf8Ptr(name);
        var pVal = ToUtf8Ptr(value);
        try { return mpv_set_property_string(ctx, pName, pVal); }
        finally
        {
            Marshal.FreeHGlobal(pName);
            Marshal.FreeHGlobal(pVal);
        }
    }

    public static string? GetPropertyString(IntPtr ctx, string name)
    {
        var pName = ToUtf8Ptr(name);
        IntPtr pResult = IntPtr.Zero;
        try
        {
            pResult = mpv_get_property_string(ctx, pName);
            return FromUtf8Ptr(pResult);
        }
        finally
        {
            if (pResult != IntPtr.Zero) mpv_free(pResult);
            Marshal.FreeHGlobal(pName);
        }
    }

    public static int SetPropertyDouble(IntPtr ctx, string name, double value)
    {
        var pName = ToUtf8Ptr(name);
        var pVal = Marshal.AllocHGlobal(sizeof(double));
        try
        {
            Marshal.StructureToPtr(value, pVal, false);
            return mpv_set_property(ctx, pName, MPV_FORMAT_DOUBLE, pVal);
        }
        finally
        {
            Marshal.FreeHGlobal(pVal);
            Marshal.FreeHGlobal(pName);
        }
    }

    public static bool TryGetPropertyDouble(IntPtr ctx, string name, out double value)
    {
        value = 0;
        var pName = ToUtf8Ptr(name);
        var pVal = Marshal.AllocHGlobal(sizeof(double));
        try
        {
            int err = mpv_get_property(ctx, pName, MPV_FORMAT_DOUBLE, pVal);
            if (err < 0) return false;
            value = Marshal.PtrToStructure<double>(pVal);
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(pVal);
            Marshal.FreeHGlobal(pName);
        }
    }

    public static int SetPropertyFlag(IntPtr ctx, string name, bool value)
    {
        var pName = ToUtf8Ptr(name);
        var pVal = Marshal.AllocHGlobal(sizeof(int));
        try
        {
            Marshal.WriteInt32(pVal, value ? 1 : 0);
            return mpv_set_property(ctx, pName, MPV_FORMAT_FLAG, pVal);
        }
        finally
        {
            Marshal.FreeHGlobal(pVal);
            Marshal.FreeHGlobal(pName);
        }
    }

    public static bool TryGetPropertyInt64(IntPtr ctx, string name, out long value)
    {
        value = 0;
        var pName = ToUtf8Ptr(name);
        var pVal = Marshal.AllocHGlobal(sizeof(long));
        try
        {
            int err = mpv_get_property(ctx, pName, MPV_FORMAT_INT64, pVal);
            if (err < 0) return false;
            value = Marshal.ReadInt64(pVal);
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(pVal);
            Marshal.FreeHGlobal(pName);
        }
    }

    public static int SetPropertyInt64(IntPtr ctx, string name, long value)
    {
        var pName = ToUtf8Ptr(name);
        var pVal = Marshal.AllocHGlobal(sizeof(long));
        try
        {
            Marshal.WriteInt64(pVal, value);
            return mpv_set_property(ctx, pName, MPV_FORMAT_INT64, pVal);
        }
        finally
        {
            Marshal.FreeHGlobal(pVal);
            Marshal.FreeHGlobal(pName);
        }
    }

    public static int Command(IntPtr ctx, params string[] commandArgs)
    {
        var ptrs = new IntPtr[commandArgs.Length + 1];
        try
        {
            for (int i = 0; i < commandArgs.Length; i++)
                ptrs[i] = ToUtf8Ptr(commandArgs[i]);
            ptrs[^1] = IntPtr.Zero;
            return mpv_command(ctx, ptrs);
        }
        finally
        {
            for (int i = 0; i < commandArgs.Length; i++)
            {
                if (ptrs[i] != IntPtr.Zero) Marshal.FreeHGlobal(ptrs[i]);
            }
        }
    }

    /// <summary>
    /// Draws a GPU-native vector ASS overlay inside libmpv (zero CPU compositing cost).
    /// </summary>
    public static int SetOsdOverlay(IntPtr ctx, int id, string assData, int resX, int resY)
    {
        if (ctx == IntPtr.Zero) return -1;

        var allocs = new List<IntPtr>(16);
        IntPtr AllocUtf8(string s)
        {
            var p = ToUtf8Ptr(s);
            allocs.Add(p);
            return p;
        }

        try
        {
            const int count = 6;
            var keys = new IntPtr[count];
            var vals = new MpvNode[count];

            keys[0] = AllocUtf8("name");
            vals[0] = new MpvNode { Format = MPV_FORMAT_STRING, Value = AllocUtf8("osd-overlay").ToInt64() };

            keys[1] = AllocUtf8("id");
            vals[1] = new MpvNode { Format = MPV_FORMAT_INT64, Value = id };

            keys[2] = AllocUtf8("format");
            vals[2] = new MpvNode { Format = MPV_FORMAT_STRING, Value = AllocUtf8("ass-events").ToInt64() };

            keys[3] = AllocUtf8("data");
            vals[3] = new MpvNode { Format = MPV_FORMAT_STRING, Value = AllocUtf8(assData).ToInt64() };

            keys[4] = AllocUtf8("res_x");
            vals[4] = new MpvNode { Format = MPV_FORMAT_INT64, Value = Math.Max(16, resX) };

            keys[5] = AllocUtf8("res_y");
            vals[5] = new MpvNode { Format = MPV_FORMAT_INT64, Value = Math.Max(16, resY) };

            int nodeSize = Marshal.SizeOf<MpvNode>();
            var pVals = Marshal.AllocHGlobal(nodeSize * count);
            allocs.Add(pVals);
            for (int i = 0; i < count; i++)
                Marshal.StructureToPtr(vals[i], IntPtr.Add(pVals, i * nodeSize), false);

            var pKeys = Marshal.AllocHGlobal(IntPtr.Size * count);
            allocs.Add(pKeys);
            for (int i = 0; i < count; i++)
                Marshal.WriteIntPtr(pKeys, i * IntPtr.Size, keys[i]);

            var list = new MpvNodeList { Num = count, Values = pVals, Keys = pKeys };
            var pList = Marshal.AllocHGlobal(Marshal.SizeOf<MpvNodeList>());
            allocs.Add(pList);
            Marshal.StructureToPtr(list, pList, false);

            var root = new MpvNode { Format = MPV_FORMAT_NODE_MAP, Value = pList.ToInt64() };
            int err = mpv_command_node(ctx, ref root, out var res);
            if (res.Format != MPV_FORMAT_NONE)
                mpv_free_node_contents(ref res);
            return err;
        }
        finally
        {
            for (int i = 0; i < allocs.Count; i++)
                Marshal.FreeHGlobal(allocs[i]);
        }
    }

    public static int RemoveOsdOverlay(IntPtr ctx, int id)
    {
        if (ctx == IntPtr.Zero) return -1;

        var allocs = new List<IntPtr>(12);
        IntPtr AllocUtf8(string s)
        {
            var p = ToUtf8Ptr(s);
            allocs.Add(p);
            return p;
        }

        try
        {
            const int count = 3;
            var keys = new IntPtr[count];
            var vals = new MpvNode[count];

            keys[0] = AllocUtf8("name");
            vals[0] = new MpvNode { Format = MPV_FORMAT_STRING, Value = AllocUtf8("osd-overlay").ToInt64() };

            keys[1] = AllocUtf8("id");
            vals[1] = new MpvNode { Format = MPV_FORMAT_INT64, Value = id };

            keys[2] = AllocUtf8("format");
            vals[2] = new MpvNode { Format = MPV_FORMAT_STRING, Value = AllocUtf8("none").ToInt64() };

            int nodeSize = Marshal.SizeOf<MpvNode>();
            var pVals = Marshal.AllocHGlobal(nodeSize * count);
            allocs.Add(pVals);
            for (int i = 0; i < count; i++)
                Marshal.StructureToPtr(vals[i], IntPtr.Add(pVals, i * nodeSize), false);

            var pKeys = Marshal.AllocHGlobal(IntPtr.Size * count);
            allocs.Add(pKeys);
            for (int i = 0; i < count; i++)
                Marshal.WriteIntPtr(pKeys, i * IntPtr.Size, keys[i]);

            var list = new MpvNodeList { Num = count, Values = pVals, Keys = pKeys };
            var pList = Marshal.AllocHGlobal(Marshal.SizeOf<MpvNodeList>());
            allocs.Add(pList);
            Marshal.StructureToPtr(list, pList, false);

            var root = new MpvNode { Format = MPV_FORMAT_NODE_MAP, Value = pList.ToInt64() };
            int err = mpv_command_node(ctx, ref root, out var res);
            if (res.Format != MPV_FORMAT_NONE)
                mpv_free_node_contents(ref res);
            return err;
        }
        finally
        {
            for (int i = 0; i < allocs.Count; i++)
                Marshal.FreeHGlobal(allocs[i]);
        }
    }
}
