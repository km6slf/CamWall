/* memx-shim - a small C interface over the MemryX MxAccl C++ runtime, for CamWall AI (P/Invoke from .NET).
 *
 * The runtime's C++ API (MX::Runtime::MxAcclMT, "manual threading" mode) is wrapped as:
 *   open model (.dfp)  ->  connect stream  ->  submit frame  ->  read results  ->  close
 * Shared mode goes through MemryX's mxa_manager service (default 127.0.0.1:10000 on Windows, /run/mxa_manager/ on
 * Linux), so several models and processes can use the module together.
 *
 * Every function returns 0 on success and a negative value on failure; mxs_last_error() describes the most recent
 * failure on the calling thread. Buffers are float32, sized as mxs_shape() reports (element counts, not bytes).
 *
 * Licence: GPL-3.0 (part of CamWall). The MemryX headers it includes are MPL-2.0.
 */
#ifndef MEMX_SHIM_H
#define MEMX_SHIM_H

#include <stdint.h>

#ifdef _WIN32
#  define MXS_API __declspec(dllexport)
#else
#  define MXS_API __attribute__((visibility("default")))
#endif

#ifdef __cplusplus
extern "C" {
#endif

typedef struct mxs_model mxs_model;

#define MXS_SHIM_VERSION 2   /* 2: several models in one DFP (mxs_num_models, mxs_model_*) */

MXS_API int mxs_shim_version(void);

/* Text of the last error on this thread ("" when none). Valid until the next call on this thread. */
MXS_API const char* mxs_last_error(void);

/* Open a compiled model. device_id -1 = all devices. server_addr NULL = platform default ("127.0.0.1" on Windows,
 * "/run/mxa_manager/" elsewhere); port 0 = 10000.
 * local_mode 0 = shared through mxa_manager; 1 = the runtime's local mode (still asks mxa_manager for the device);
 * 2 = no mxa_manager at all (exclusive use of the module; nothing else may use it meanwhile).
 * Buffers are in the original model's layout (use_model_shape): channel first (NCHW) for ONNX models. */
MXS_API mxs_model* mxs_open(const char* dfp_path, int device_id, const char* server_addr, int port, int local_mode);

/* Number of input and output feature maps of model 0 in the DFP. */
MXS_API int mxs_info(mxs_model* m, int* n_inputs, int* n_outputs, int* n_chips);

/* Shape of one feature map as the runtime reports it, channel last {h, w, z, c}, its element count (the size of
 * the buffer to pass), and its layer name (the ONNX tensor name). */
MXS_API int mxs_shape(mxs_model* m, int is_output, int index, int64_t* hwzc4, int64_t* elements, char* name, int name_len);

/* Declare a stream (one per camera or per worker). Streams are independent queues on the same model. */
MXS_API int mxs_connect_stream(mxs_model* m, int stream_id);

/* Submit one frame (one buffer per input feature map). timeout_ms 0 = wait for space. Returns 1 when the
 * frame was queued, 0 on time-out, negative on error. */
MXS_API int mxs_submit(mxs_model* m, int stream_id, const float* const* inputs, int n_inputs, int timeout_ms);

/* Read the results of the oldest submitted frame on a stream. Returns 1 with outputs filled, 0 on time-out. */
MXS_API int mxs_read(mxs_model* m, int stream_id, float* const* outputs, int n_outputs, int timeout_ms);

/* Hottest chip temperature in degrees C, or -1 when not available. */
MXS_API float mxs_temperature(mxs_model* m);

/* Version 2: a DFP compiled from several models (mx_nc -m a.onnx b.onnx) holds them side by side on the module.
 * The calls above address model 0; these take the model index (0 .. mxs_num_models() - 1). Streams are per model. */
MXS_API int mxs_num_models(mxs_model* m);
MXS_API int mxs_model_info(mxs_model* m, int model, int* n_inputs, int* n_outputs);
MXS_API int mxs_model_shape(mxs_model* m, int model, int is_output, int index, int64_t* hwzc4, int64_t* elements, char* name, int name_len);
MXS_API int mxs_model_submit(mxs_model* m, int model, int stream_id, const float* const* inputs, int n_inputs, int timeout_ms);
MXS_API int mxs_model_read(mxs_model* m, int model, int stream_id, float* const* outputs, int n_outputs, int timeout_ms);

MXS_API void mxs_close(mxs_model* m);

#ifdef __cplusplus
}
#endif

#endif
