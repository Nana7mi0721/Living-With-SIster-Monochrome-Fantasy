#include <ace/xcomponent/native_interface_xcomponent.h>
#include <napi/native_api.h>
#include <native_vsync/native_vsync.h>
#include <ohaudio/native_audiorenderer.h>
#include <ohaudio/native_audiostreambuilder.h>
#include <climits>
#include <cstdint>
#include <cstring>
#include <mutex>
#include <string>

extern "C" {
const char *lwsmf_shell_version(void);
int lwsmf_shell_ios_main(int argc, char *argv[]);
void lwsmf_shell_set_insets(uint32_t left, uint32_t top, uint32_t right, uint32_t bottom);
bool lwsmf_shell_set_lan_ipv4_hint(uint32_t address);
void lwsmf_shell_on_audio_focus(bool focused);
void lwsmf_shell_on_lifecycle(uint32_t tag);
bool lwsmf_shell_set_files_dir(const char *path);
bool lwsmf_shell_harmony_start(void *window, uint64_t width, uint64_t height);
void lwsmf_shell_harmony_resize(uint64_t width, uint64_t height);
void lwsmf_shell_harmony_touch(int32_t id, int32_t type, float xPos, float yPos);
void lwsmf_shell_harmony_frame(int64_t timestamp);
void lwsmf_shell_harmony_stop();
void lwsmf_shell_render_audio(int16_t *samples, uint32_t frames);
bool lwsmf_shell_import_save(const char *path);
bool lwsmf_shell_export_save(const char *path);
}

namespace {
std::mutex lifecycle;
std::string filesDir;
void *surface = nullptr;
OH_NativeVSync *vsync = nullptr;
OH_AudioRenderer *audio = nullptr;
bool foreground = false;
bool pending = false;

int32_t render(OH_AudioRenderer *, void *, void *buffer, int32_t bytes) {
    if (!buffer || bytes <= 0) return -1;
    if (bytes % 4 != 0) {
        std::memset(buffer, 0, bytes);
        return 0;
    }
    lwsmf_shell_render_audio(static_cast<int16_t *>(buffer), bytes / 4);
    return 0;
}

OH_AudioRenderer *createAudio() {
    OH_AudioStreamBuilder *builder = nullptr;
    if (OH_AudioStreamBuilder_Create(&builder, AUDIOSTREAM_TYPE_RENDERER) != AUDIOSTREAM_SUCCESS) return nullptr;
    OH_AudioRenderer_Callbacks callbacks{};
    callbacks.OH_AudioRenderer_OnWriteData = render;
    OH_AudioRenderer *renderer = nullptr;
    if (OH_AudioStreamBuilder_SetSamplingRate(builder, 48000) == AUDIOSTREAM_SUCCESS &&
        OH_AudioStreamBuilder_SetChannelCount(builder, 2) == AUDIOSTREAM_SUCCESS &&
        OH_AudioStreamBuilder_SetSampleFormat(builder, AUDIOSTREAM_SAMPLE_S16LE) == AUDIOSTREAM_SUCCESS &&
        OH_AudioStreamBuilder_SetEncodingType(builder, AUDIOSTREAM_ENCODING_TYPE_RAW) == AUDIOSTREAM_SUCCESS &&
        OH_AudioStreamBuilder_SetRendererInfo(builder, AUDIOSTREAM_USAGE_GAME) == AUDIOSTREAM_SUCCESS &&
        OH_AudioStreamBuilder_SetRendererCallback(builder, callbacks, nullptr) == AUDIOSTREAM_SUCCESS) {
        OH_AudioStreamBuilder_GenerateRenderer(builder, &renderer);
    }
    OH_AudioStreamBuilder_Destroy(builder);
    return renderer;
}

void scheduleFrame();

void frame(long long timestamp, void *source) {
    std::lock_guard lock(lifecycle);
    if (source != vsync) return;
    pending = false;
    if (!foreground || !surface) return;
    lwsmf_shell_harmony_frame(timestamp);
    scheduleFrame();
}

void scheduleFrame() {
    if (!pending && vsync) pending = OH_NativeVSync_RequestFrame(vsync, frame, vsync) == 0;
}

void updatePlayback() {
    if (!surface) return;
    lwsmf_shell_on_lifecycle(foreground ? 1u : 0u);
    lwsmf_shell_on_audio_focus(foreground && audio != nullptr);
    if (foreground) {
        if (audio) OH_AudioRenderer_Start(audio);
        scheduleFrame();
    } else if (audio) {
        OH_AudioRenderer_Pause(audio);
    }
}

void created(OH_NativeXComponent *component, void *window) {
    std::lock_guard lock(lifecycle);
    if (filesDir.empty() || !window || surface) return;
    uint64_t width = 0, height = 0;
    if (OH_NativeXComponent_GetXComponentSize(component, window, &width, &height) != 0) return;
    vsync = OH_NativeVSync_Create("lwsmf", 5);
    if (!vsync) return;
    if (!lwsmf_shell_harmony_start(window, width, height)) {
        OH_NativeVSync_Destroy(vsync);
        vsync = nullptr;
        return;
    }
    surface = window;
    audio = createAudio();
    updatePlayback();
}

void changed(OH_NativeXComponent *component, void *window) {
    std::lock_guard lock(lifecycle);
    uint64_t width = 0, height = 0;
    if (surface && window == surface && OH_NativeXComponent_GetXComponentSize(component, window, &width, &height) == 0)
        lwsmf_shell_harmony_resize(width, height);
}

void destroyed(OH_NativeXComponent *, void *window) {
    std::unique_lock lock(lifecycle);
    if (!surface || window != surface) return;
    auto *old = vsync;
    vsync = nullptr;
    pending = false;
    if (foreground) {
        lwsmf_shell_on_audio_focus(false);
        lwsmf_shell_on_lifecycle(0);
    }
    if (audio) {
        OH_AudioRenderer_Stop(audio);
        OH_AudioRenderer_Release(audio);
        audio = nullptr;
    }
    lwsmf_shell_harmony_stop();
    surface = nullptr;
    lock.unlock();
    OH_NativeVSync_Destroy(old);
}

void touched(OH_NativeXComponent *component, void *window) {
    std::lock_guard lock(lifecycle);
    OH_NativeXComponent_TouchEvent event{};
    if (surface && window == surface && OH_NativeXComponent_GetTouchEvent(component, window, &event) == 0)
        lwsmf_shell_harmony_touch(event.id, event.type, event.x, event.y);
}

napi_value boolean(napi_env env, bool value) {
    napi_value result = nullptr;
    napi_get_boolean(env, value, &result);
    return result;
}

napi_value argument(napi_env env, napi_callback_info info) {
    size_t count = 1;
    napi_value value = nullptr;
    if (napi_get_cb_info(env, info, &count, &value, nullptr, nullptr) != napi_ok || count != 1) return nullptr;
    return value;
}

napi_value setFilesDir(napi_env env, napi_callback_info info) {
    const auto value = argument(env, info);
    size_t length = 0, written = 0;
    char path[PATH_MAX];
    if (!value || napi_get_value_string_utf8(env, value, nullptr, 0, &length) != napi_ok || length >= sizeof(path) ||
        napi_get_value_string_utf8(env, value, path, sizeof(path), &written) != napi_ok || written != length ||
        path[0] != '/' || std::strlen(path) != length) return boolean(env, false);
    std::lock_guard lock(lifecycle);
    if (!filesDir.empty()) return boolean(env, filesDir == path);
    if (!lwsmf_shell_set_files_dir(path)) return boolean(env, false);
    filesDir = path;
    return boolean(env, true);
}

napi_value setForeground(napi_env env, napi_callback_info info) {
    bool active = false;
    if (napi_get_value_bool(env, argument(env, info), &active) != napi_ok) return nullptr;
    std::lock_guard lock(lifecycle);
    if (foreground != active) {
        foreground = active;
        updatePlayback();
    }
    return nullptr;
}

napi_value transferSave(napi_env env, napi_callback_info info) {
    bool exporting = false;
    if (napi_get_value_bool(env, argument(env, info), &exporting) != napi_ok) return boolean(env, false);
    std::lock_guard lock(lifecycle);
    if (!surface) return boolean(env, false);
    const auto path = filesDir + "/transfer.tmp";
    return boolean(env, exporting ? lwsmf_shell_export_save(path.c_str()) : lwsmf_shell_import_save(path.c_str()));
}

napi_value init(napi_env env, napi_value exports) {
    napi_property_descriptor properties[] = {
        {"setFilesDir", nullptr, setFilesDir, nullptr, nullptr, nullptr, napi_default, nullptr},
        {"setForeground", nullptr, setForeground, nullptr, nullptr, nullptr, napi_default, nullptr},
        {"transferSave", nullptr, transferSave, nullptr, nullptr, nullptr, napi_default, nullptr},
    };
    napi_define_properties(env, exports, 3, properties);
    napi_value object = nullptr;
    void *native = nullptr;
    if (napi_get_named_property(env, exports, OH_NATIVE_XCOMPONENT_OBJ, &object) == napi_ok &&
        napi_unwrap(env, object, &native) == napi_ok && native) {
        static OH_NativeXComponent_Callback callbacks{created, changed, destroyed, touched};
        OH_NativeXComponent_RegisterCallback(static_cast<OH_NativeXComponent *>(native), &callbacks);
    }
    return exports;
}

napi_module module = {1, 0, nullptr, init, "lwsmf_shell", nullptr, {nullptr}};
}

extern "C" __attribute__((constructor)) void registerLwsmf() {
    napi_module_register(&module);
}
