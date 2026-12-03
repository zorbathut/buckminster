"""Unit tests for the web provider's header lockstep check, on small fixture headers shaped like webgpu.h."""

import unittest

from lib import emdawnwebgpu

_SHARED = """
#define WGPU_WHOLE_SIZE (SIZE_MAX)
#define WGPU_EXPORT __attribute__((visibility("default")))
typedef enum WGPUTextureFormat {
    WGPUTextureFormat_Undefined = 0x00000000,
    WGPUTextureFormat_RGBA8Unorm = 0x00000016, // a comment
    WGPUTextureFormat_Force32 = 0x7FFFFFFF
} WGPUTextureFormat WGPU_ENUM_ATTRIBUTE;
typedef struct WGPUExtent3D {
    uint32_t width;
    uint32_t height;
    uint32_t depthOrArrayLayers;
} WGPUExtent3D WGPU_STRUCTURE_ATTRIBUTE;
static const WGPUBufferUsage WGPUBufferUsage_MapRead = 0x0000000000000001;
typedef void (*WGPUBufferMapCallback)(WGPUMapAsyncStatus status, WGPU_NULLABLE void* userdata1) WGPU_FUNCTION_ATTRIBUTE;
WGPU_EXPORT WGPU_NULLABLE WGPUBuffer wgpuDeviceCreateBuffer(WGPUDevice device, WGPUBufferDescriptor const * descriptor) WGPU_FUNCTION_ATTRIBUTE;
"""

# What Dawn adds for the canvas, as webgpu-sys hand-declares it.
_CANVAS = """
typedef enum WGPUSType {
    WGPUSType_ShaderSourceWGSL = 0x00000002,
    WGPUSType_EmscriptenSurfaceSourceCanvasHTMLSelector = 0x00040000,
} WGPUSType WGPU_ENUM_ATTRIBUTE;
typedef struct WGPUEmscriptenSurfaceSourceCanvasHTMLSelector {
    WGPUChainedStruct chain;
    WGPUStringView selector;
} WGPUEmscriptenSurfaceSourceCanvasHTMLSelector WGPU_STRUCTURE_ATTRIBUTE;
"""


class Lockstep(unittest.TestCase):
    def test_agreeing_headers_pass_whatever_their_formatting(self) -> None:
        reformatted = _SHARED.replace("    uint32_t height;", "    uint32_t   height ;")
        problems = emdawnwebgpu.disagreements(emdawnwebgpu.parse_header(_SHARED), emdawnwebgpu.parse_header(reformatted + _CANVAS))
        self.assertEqual(problems, [])

    def test_a_differing_enum_value_is_flagged(self) -> None:
        dawn = _SHARED.replace("RGBA8Unorm = 0x00000016", "RGBA8Unorm = 0x00000017") + _CANVAS
        problems = emdawnwebgpu.disagreements(emdawnwebgpu.parse_header(_SHARED), emdawnwebgpu.parse_header(dawn))
        self.assertEqual(len(problems), 1)
        self.assertIn("WGPUTextureFormat_RGBA8Unorm", problems[0])

    def test_a_differing_struct_field_is_flagged(self) -> None:
        dawn = _SHARED.replace("uint32_t depthOrArrayLayers;", "uint64_t depthOrArrayLayers;") + _CANVAS
        problems = emdawnwebgpu.disagreements(emdawnwebgpu.parse_header(_SHARED), emdawnwebgpu.parse_header(dawn))
        self.assertEqual(len(problems), 1)
        self.assertIn("WGPUExtent3D", problems[0])

    def test_differing_defines_and_flags_are_flagged_but_attribute_macros_are_not(self) -> None:
        dawn = _SHARED.replace("(SIZE_MAX)", "(UINT64_MAX)").replace("= 0x0000000000000001;", "= 0x0000000000000002;").replace('__attribute__((visibility("default")))', "") + _CANVAS
        problems = emdawnwebgpu.disagreements(emdawnwebgpu.parse_header(_SHARED), emdawnwebgpu.parse_header(dawn))
        self.assertEqual(len(problems), 2)

    # Parameter names and nullability annotations aren't ABI; types are.
    def test_prototypes_and_callbacks_compare_by_type(self) -> None:
        renamed = _SHARED.replace("WGPUDevice device,", "WGPUDevice dev,").replace("WGPU_NULLABLE WGPUBuffer", "WGPUBuffer") + _CANVAS
        self.assertEqual(emdawnwebgpu.disagreements(emdawnwebgpu.parse_header(_SHARED), emdawnwebgpu.parse_header(renamed)), [])
        retyped = _SHARED.replace("WGPUBufferDescriptor const * descriptor", "WGPUBufferDescriptor * descriptor").replace("WGPUMapAsyncStatus status,", "uint64_t status,") + _CANVAS
        problems = emdawnwebgpu.disagreements(emdawnwebgpu.parse_header(_SHARED), emdawnwebgpu.parse_header(retyped))
        self.assertEqual(len(problems), 2)
        self.assertTrue(any("wgpuDeviceCreateBuffer" in problem for problem in problems))
        self.assertTrue(any("WGPUBufferMapCallback" in problem for problem in problems))

    def test_an_unreadable_value_is_a_stage_error(self) -> None:
        with self.assertRaises(emdawnwebgpu.StageError):
            emdawnwebgpu.parse_header(_SHARED.replace("0x00000016", "SOME_MACRO"))

    def test_items_only_one_side_has_are_fine(self) -> None:
        dawn = _SHARED.replace("    uint32_t depthOrArrayLayers;\n} WGPUExtent3D WGPU_STRUCTURE_ATTRIBUTE;", "    uint32_t depthOrArrayLayers;\n} WGPUExtent3D WGPU_STRUCTURE_ATTRIBUTE;\ntypedef struct WGPUDawnOnly {\n    int x;\n} WGPUDawnOnly;") + _CANVAS
        self.assertEqual(emdawnwebgpu.disagreements(emdawnwebgpu.parse_header(_SHARED), emdawnwebgpu.parse_header(dawn)), [])

    def test_the_hand_declared_canvas_source_must_match(self) -> None:
        missing = emdawnwebgpu.disagreements(emdawnwebgpu.parse_header(_SHARED), emdawnwebgpu.parse_header(_SHARED))
        self.assertEqual(len(missing), 2, "both the struct and the sType are missing")
        moved = emdawnwebgpu.disagreements(emdawnwebgpu.parse_header(_SHARED), emdawnwebgpu.parse_header(_SHARED + _CANVAS.replace("0x00040000", "0x00040001")))
        self.assertEqual(len(moved), 1)
        self.assertIn("EmscriptenSurfaceSourceCanvasHTMLSelector", moved[0])


if __name__ == "__main__":
    unittest.main()
