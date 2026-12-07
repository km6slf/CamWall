// memx-shim - see memx_shim.h.
#include "memx_shim.h"

#include <memx/accl/MxAcclMT.h>

#include <exception>
#include <mutex>
#include <set>
#include <string>
#include <vector>

struct mxs_model {
    MX::Runtime::MxAcclMT* accl = nullptr;
    std::vector<MX::Types::MxModelInfo> info;   // one per model in the DFP
    std::set<int> streams;
    std::mutex lock;   // guards `streams`; MxAcclMT itself is safe for concurrent send/receive on different streams
    int chips = 0;
};

static thread_local std::string g_err;

static void set_err(const char* where, const char* what) {
    g_err = std::string(where) + ": " + (what ? what : "unknown error");
}

static bool bad_model(mxs_model* m, int model, const char* where) {
    if (!m) { set_err(where, "no model"); return true; }
    if (model < 0 || model >= (int)m->info.size()) { set_err(where, "model index out of range"); return true; }
    return false;
}

extern "C" {

MXS_API int mxs_shim_version(void) { return MXS_SHIM_VERSION; }

MXS_API const char* mxs_last_error(void) { return g_err.c_str(); }

MXS_API mxs_model* mxs_open(const char* dfp_path, int device_id, const char* server_addr, int port, int local_mode) {
    g_err.clear();
    if (!dfp_path) { set_err("open", "no model path"); return nullptr; }
#ifdef _WIN32
    std::string addr = server_addr && *server_addr ? server_addr : "127.0.0.1";
#else
    std::string addr = server_addr && *server_addr ? server_addr : "/run/mxa_manager/";
#endif
    unsigned int base = port > 0 ? (unsigned int)port : 10000u;
    auto* m = new mxs_model();
    try {
        // without the manager the runtime needs a real device id ("Invalid device id: -1")
        std::vector<int> devices{local_mode == 2 && device_id < 0 ? 0 : device_id};
        MX::RPC::SchedulerOptions sched{600, 0, false, 16, 12};
        MX::RPC::ClientOptions client{false, 0};
        // use_model_shape {true, true}: buffers are in the ONNX model's own layout (NCHW); the runtime transposes.
        // local_mode 2 = ignore_server: drive the module directly, without mxa_manager (exclusive).
        m->accl = new MX::Runtime::MxAcclMT(std::filesystem::path(dfp_path), devices, {true, true}, local_mode != 0,
                                            sched, client, addr, base, local_mode == 2);
        int n = m->accl->get_num_models();
        if (n < 1) n = 1;
        for (int i = 0; i < n; i++) m->info.push_back(m->accl->get_model_info(i));
        m->chips = m->accl->get_dfp_num_chips();
        return m;
    } catch (const std::exception& e) {
        set_err("open", e.what());
    } catch (...) {
        set_err("open", "MemryX runtime failed");
    }
    delete m->accl;
    delete m;
    return nullptr;
}

MXS_API int mxs_num_models(mxs_model* m) {
    if (!m) { set_err("models", "no model"); return -1; }
    return (int)m->info.size();
}

MXS_API int mxs_model_info(mxs_model* m, int model, int* n_inputs, int* n_outputs) {
    if (bad_model(m, model, "info")) return -1;
    if (n_inputs) *n_inputs = m->info[model].num_in_featuremaps;
    if (n_outputs) *n_outputs = m->info[model].num_out_featuremaps;
    return 0;
}

MXS_API int mxs_info(mxs_model* m, int* n_inputs, int* n_outputs, int* n_chips) {
    if (mxs_model_info(m, 0, n_inputs, n_outputs) != 0) return -1;
    if (n_chips) *n_chips = m->chips;
    return 0;
}

MXS_API int mxs_model_shape(mxs_model* m, int model, int is_output, int index, int64_t* hwzc4, int64_t* elements, char* name, int name_len) {
    if (bad_model(m, model, "shape")) return -1;
    auto& mi = m->info[model];
    auto& shapes = is_output ? mi.out_featuremap_shapes : mi.in_featuremap_shapes;
    auto& sizes = is_output ? mi.out_featuremap_sizes : mi.in_featuremap_sizes;
    auto& names = is_output ? mi.output_layer_names : mi.input_layer_names;
    if (index < 0 || index >= (int)shapes.size()) { set_err("shape", "index out of range"); return -1; }
    try {
        MX::Types::ShapeVector sv = shapes[index];
        std::vector<int64_t> cl = sv.chlast_shape();
        for (int i = 0; i < 4; i++) hwzc4[i] = i < (int)cl.size() ? cl[i] : 1;
        if (elements) *elements = index < (int)sizes.size() ? (int64_t)sizes[index] : 0;
        if (name && name_len > 0) {
            std::string n = index < (int)names.size() ? names[index] : std::string();
            size_t k = n.size() < (size_t)(name_len - 1) ? n.size() : (size_t)(name_len - 1);
            n.copy(name, k);
            name[k] = 0;
        }
        return 0;
    } catch (const std::exception& e) { set_err("shape", e.what()); return -2; }
}

MXS_API int mxs_shape(mxs_model* m, int is_output, int index, int64_t* hwzc4, int64_t* elements, char* name, int name_len) {
    return mxs_model_shape(m, 0, is_output, index, hwzc4, elements, name, name_len);
}

MXS_API int mxs_connect_stream(mxs_model* m, int stream_id) {
    if (!m) { set_err("connect", "no model"); return -1; }
    std::lock_guard<std::mutex> g(m->lock);
    m->streams.insert(stream_id);
    return 0;
}

MXS_API int mxs_model_submit(mxs_model* m, int model, int stream_id, const float* const* inputs, int n_inputs, int timeout_ms) {
    if (bad_model(m, model, "submit")) return -1;
    if (!inputs) { set_err("submit", "bad arguments"); return -1; }
    if (n_inputs != m->info[model].num_in_featuremaps) { set_err("submit", "wrong number of inputs"); return -1; }
    try {
        std::vector<float*> in;
        for (int i = 0; i < n_inputs; i++) in.push_back(const_cast<float*>(inputs[i]));
        return m->accl->send_input(in, model, stream_id, timeout_ms) ? 1 : 0;
    } catch (const std::exception& e) { set_err("submit", e.what()); return -2; }
    catch (...) { set_err("submit", "MemryX runtime failed"); return -2; }
}

MXS_API int mxs_submit(mxs_model* m, int stream_id, const float* const* inputs, int n_inputs, int timeout_ms) {
    return mxs_model_submit(m, 0, stream_id, inputs, n_inputs, timeout_ms);
}

MXS_API int mxs_model_read(mxs_model* m, int model, int stream_id, float* const* outputs, int n_outputs, int timeout_ms) {
    if (bad_model(m, model, "read")) return -1;
    if (!outputs) { set_err("read", "bad arguments"); return -1; }
    if (n_outputs != m->info[model].num_out_featuremaps) { set_err("read", "wrong number of outputs"); return -1; }
    try {
        std::vector<float*> out(outputs, outputs + n_outputs);
        return m->accl->receive_output(out, model, stream_id, timeout_ms) ? 1 : 0;
    } catch (const std::exception& e) { set_err("read", e.what()); return -2; }
    catch (...) { set_err("read", "MemryX runtime failed"); return -2; }
}

MXS_API int mxs_read(mxs_model* m, int stream_id, float* const* outputs, int n_outputs, int timeout_ms) {
    return mxs_model_read(m, 0, stream_id, outputs, n_outputs, timeout_ms);
}

MXS_API float mxs_temperature(mxs_model* m) {
    if (!m) return -1;
    try { return m->accl->get_max_temperature(0); } catch (...) { return -1; }
}

MXS_API void mxs_close(mxs_model* m) {
    if (!m) return;
    try { delete m->accl; } catch (...) {}
    delete m;
}

}  // extern "C"
