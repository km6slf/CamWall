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
    MX::Types::MxModelInfo info;
    std::set<int> streams;
    std::mutex lock;   // guards `streams`; MxAcclMT itself is safe for concurrent send/receive on different streams
    int chips = 0;
};

static thread_local std::string g_err;

static void set_err(const char* where, const char* what) {
    g_err = std::string(where) + ": " + (what ? what : "unknown error");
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
        m->info = m->accl->get_model_info(0);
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

MXS_API int mxs_info(mxs_model* m, int* n_inputs, int* n_outputs, int* n_chips) {
    if (!m) { set_err("info", "no model"); return -1; }
    if (n_inputs) *n_inputs = m->info.num_in_featuremaps;
    if (n_outputs) *n_outputs = m->info.num_out_featuremaps;
    if (n_chips) *n_chips = m->chips;
    return 0;
}

MXS_API int mxs_shape(mxs_model* m, int is_output, int index, int64_t* hwzc4, int64_t* elements, char* name, int name_len) {
    if (!m) { set_err("shape", "no model"); return -1; }
    auto& shapes = is_output ? m->info.out_featuremap_shapes : m->info.in_featuremap_shapes;
    auto& sizes = is_output ? m->info.out_featuremap_sizes : m->info.in_featuremap_sizes;
    auto& names = is_output ? m->info.output_layer_names : m->info.input_layer_names;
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

MXS_API int mxs_connect_stream(mxs_model* m, int stream_id) {
    if (!m) { set_err("connect", "no model"); return -1; }
    std::lock_guard<std::mutex> g(m->lock);
    m->streams.insert(stream_id);
    return 0;
}

MXS_API int mxs_submit(mxs_model* m, int stream_id, const float* const* inputs, int n_inputs, int timeout_ms) {
    if (!m || !inputs) { set_err("submit", "bad arguments"); return -1; }
    if (n_inputs != m->info.num_in_featuremaps) { set_err("submit", "wrong number of inputs"); return -1; }
    try {
        std::vector<float*> in;
        for (int i = 0; i < n_inputs; i++) in.push_back(const_cast<float*>(inputs[i]));
        return m->accl->send_input(in, 0, stream_id, timeout_ms) ? 1 : 0;
    } catch (const std::exception& e) { set_err("submit", e.what()); return -2; }
    catch (...) { set_err("submit", "MemryX runtime failed"); return -2; }
}

MXS_API int mxs_read(mxs_model* m, int stream_id, float* const* outputs, int n_outputs, int timeout_ms) {
    if (!m || !outputs) { set_err("read", "bad arguments"); return -1; }
    if (n_outputs != m->info.num_out_featuremaps) { set_err("read", "wrong number of outputs"); return -1; }
    try {
        std::vector<float*> out(outputs, outputs + n_outputs);
        return m->accl->receive_output(out, 0, stream_id, timeout_ms) ? 1 : 0;
    } catch (const std::exception& e) { set_err("read", e.what()); return -2; }
    catch (...) { set_err("read", "MemryX runtime failed"); return -2; }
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
