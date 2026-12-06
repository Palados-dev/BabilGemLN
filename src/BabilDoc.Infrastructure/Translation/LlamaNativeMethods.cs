namespace BabilDoc.Infrastructure.Translation;

using System;
using System.Runtime.InteropServices;
using BabilDoc.Core.Native;

/// <summary>
/// Native P/Invoke methods and structs for llama.dll inference library.
/// </summary>
public static class LlamaNativeMethods
{
    private const string LlamaLibraryName = "llama.dll";

    static LlamaNativeMethods()
    {
        // Ensure assembly is registered with NativeLibraryResolver for runtime DLL redirection
        NativeLibraryResolver.Register(typeof(LlamaNativeMethods).Assembly);
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct LlamaModelParams
    {
        public int n_gpu_layers;
        public int split_mode;
        public int main_gpu;
        public IntPtr tensor_split;
        public IntPtr progress_callback;
        public IntPtr progress_callback_user_data;
        public IntPtr kv_overrides;
        [MarshalAs(UnmanagedType.I1)] public bool vocab_only;
        [MarshalAs(UnmanagedType.I1)] public bool use_mmap;
        [MarshalAs(UnmanagedType.I1)] public bool use_mlock;
        [MarshalAs(UnmanagedType.I1)] public bool check_tensors;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct LlamaContextParams
    {
        public uint n_ctx;
        public uint n_batch;
        public uint n_ubatch;
        public uint n_seq_max;
        public int n_threads;
        public int n_threads_batch;
        public int rope_scaling_type;
        public int pooling_type;
        public int attention_type;
        public float rope_freq_base;
        public float rope_freq_scale;
        public float yarn_ext_factor;
        public float yarn_attn_factor;
        public float yarn_beta_fast;
        public float yarn_beta_slow;
        public uint yarn_orig_ctx;
        public float defrag_thold;
        public IntPtr cb_eval;
        public IntPtr cb_eval_user_data;
        public int type_k;
        public int type_v;
        [MarshalAs(UnmanagedType.I1)] public bool logits_all;
        [MarshalAs(UnmanagedType.I1)] public bool embeddings;
        [MarshalAs(UnmanagedType.I1)] public bool offload_kqv;
        [MarshalAs(UnmanagedType.I1)] public bool flash_attn;
        [MarshalAs(UnmanagedType.I1)] public bool no_perf;
        public IntPtr abort_callback;
        public IntPtr abort_callback_user_data;
    }

    [DllImport(LlamaLibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void llama_backend_init();

    [DllImport(LlamaLibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void llama_backend_free();

    [DllImport(LlamaLibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern LlamaModelParams llama_model_default_params();

    [DllImport(LlamaLibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern LlamaContextParams llama_context_default_params();

    [DllImport(LlamaLibraryName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    public static extern IntPtr llama_load_model_from_file(string path_model, LlamaModelParams model_params);

    [DllImport(LlamaLibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void llama_free_model(IntPtr model);

    [DllImport(LlamaLibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr llama_new_context_with_model(IntPtr model, LlamaContextParams ctx_params);

    [DllImport(LlamaLibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void llama_free(IntPtr ctx);

    [DllImport(LlamaLibraryName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    public static extern int llama_tokenize(IntPtr model, string text, int text_len, [Out] int[] tokens, int n_max_tokens, [MarshalAs(UnmanagedType.I1)] bool add_special, [MarshalAs(UnmanagedType.I1)] bool parse_special);

    [DllImport(LlamaLibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int llama_token_to_piece(IntPtr model, int token, [Out] byte[] buf, int length, int lstrip, [MarshalAs(UnmanagedType.I1)] bool special);
}
