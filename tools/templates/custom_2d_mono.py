# GodotSharp 4.7.2 binds Viewport's 3D and physics methods even in 2D projects.
# Keep disable_3d, disable_physics_* and disable_navigation_* unset.

target = "template_release"
module_mono_enabled = "yes"
production = "yes"
optimize = "speed"
debug_symbols = "no"
separate_debug_symbols = "no"

vulkan = "no"
use_volk = "no"
accesskit = "no"

# The dummy servers preserve the public API, including GameRoot's PhysicsServer2D.set_active().
module_godot_physics_2d_enabled = "no"
module_godot_physics_3d_enabled = "no"
module_jolt_physics_enabled = "no"
module_navigation_2d_enabled = "no"

# These modules own ClassDB types exposed by GodotSharp, including NavigationMeshGenerator.
module_navigation_3d_enabled = "yes"
module_interactive_music_enabled = "yes"
module_jsonrpc_enabled = "yes"
module_visual_shader_enabled = "yes"

# Save transfer needs Crypto and ZIP. Diagnostics use RegEx for path redaction.
module_gdscript_enabled = "yes"
module_mbedtls_enabled = "yes"
module_regex_enabled = "yes"
module_zip_enabled = "yes"

# CJK shaping and system font fallback use the advanced text server and FreeType.
module_freetype_enabled = "yes"
module_text_server_adv_enabled = "yes"
module_text_server_fb_enabled = "no"
module_msdfgen_enabled = "no"
module_svg_enabled = "no"

# The media and mod loaders accept BMP, TGA and MP3. ASTC needs a CPU fallback.
module_astcenc_enabled = "yes"
module_bmp_enabled = "yes"
module_jpg_enabled = "yes"
module_mp3_enabled = "yes"
module_ogg_enabled = "yes"
module_tga_enabled = "yes"
module_vorbis_enabled = "yes"
module_webp_enabled = "yes"

module_basis_universal_enabled = "no"
module_bcdec_enabled = "no"
module_betsy_enabled = "no"
module_camera_enabled = "no"
module_csg_enabled = "no"
module_cvtt_enabled = "no"
module_dds_enabled = "no"
module_enet_enabled = "no"
module_etcpak_enabled = "no"
module_fbx_enabled = "no"
module_gltf_enabled = "no"
module_gridmap_enabled = "no"
module_hdr_enabled = "no"
module_ktx_enabled = "no"
module_meshoptimizer_enabled = "no"
module_mobile_vr_enabled = "no"
module_multiplayer_enabled = "no"
module_noise_enabled = "no"
module_openxr_enabled = "no"
module_raycast_enabled = "no"
module_theora_enabled = "no"
module_tinyexr_enabled = "no"
module_upnp_enabled = "no"
module_vhacd_enabled = "no"
module_webrtc_enabled = "no"
module_websocket_enabled = "no"
module_webxr_enabled = "no"
module_xatlas_unwrap_enabled = "no"
