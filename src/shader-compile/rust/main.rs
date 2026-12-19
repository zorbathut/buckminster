//! buckminster-shader-compile: the Naga half of the shader build (tools/lib/shadergen.py runs DXC, then this). Reads each SPIR-V module named on the command line and prints one JSON object to stdout, whose `outcomes` array holds one element per input in order: the WGSL plus its reflection (entry points with their vertex inputs and the resources each uses, and the module's resources with what a bind group layout needs, a uniform buffer's member layout included), or the reason that input failed. A per-input failure is data, so shadergen can attribute it to the HLSL file it came from; only usage and I/O errors exit nonzero.

use std::process::ExitCode;

use naga::back::wgsl;
use naga::common::wgsl::TypeContext;
use naga::front::spv;
use naga::valid::{Capabilities, ModuleInfo, ValidationFlags, Validator};
use serde::Serialize;

#[derive(Serialize)]
#[serde(untagged)]
enum Outcome {
    Compiled {
        wgsl: String,
        entry_points: Vec<EntryPoint>,
        resources: Vec<Resource>,
        // What the build should tell the author without failing it (vulkan_layout_warnings).
        warnings: Vec<String>,
    },
    Failed {
        error: String,
    },
}

#[derive(Serialize)]
struct Output {
    outcomes: Vec<Outcome>,
}

#[derive(Serialize)]
struct EntryPoint {
    name: String,
    stage: &'static str,
    // A vertex entry point's inputs, which meshes feed; empty for other stages, whose inputs come from the previous stage.
    inputs: Vec<VertexInput>,
    // Names of the module's resources this entry point reads or writes, sorted.
    resources: Vec<String>,
}

// A vertex input by its HLSL semantic, which is how meshes are matched to shaders: HLSL semantics are case-insensitive and a missing index means 0, so `texcoord` reads as TEXCOORD index 0. The location is DXC's, by declaration order.
#[derive(Serialize)]
struct VertexInput {
    semantic: String,
    index: u32,
    location: u32,
    #[serde(rename = "type")]
    ty: String,
}

#[derive(Serialize)]
struct Resource {
    name: String,
    group: u32,
    binding: u32,
    #[serde(flatten)]
    kind: ResourceKind,
}

// What a bind group layout entry needs, in WebGPU's vocabulary.
#[derive(Serialize)]
#[serde(tag = "kind", rename_all = "snake_case")]
enum ResourceKind {
    Uniform {
        size: u32,
        members: Vec<Member>,
    },
    // A storage buffer's layout isn't reflected yet: nothing reads one through reflection.
    Storage {
        read_only: bool,
    },
    Texture {
        sample_type: &'static str,
        view_dimension: &'static str,
        multisampled: bool,
    },
    StorageTexture {
        format: &'static str,
        access: &'static str,
        view_dimension: &'static str,
    },
    Sampler {
        comparison: bool,
    },
}

#[derive(Serialize)]
struct Member {
    name: String,
    offset: u32,
    // The member type's own size, without the padding that may follow it; an array's is the whole array's.
    size: u32,
    // WGSL type syntax, with HLSL's names for structs.
    #[serde(rename = "type")]
    ty: String,
    // An array member's element count and stride.
    #[serde(skip_serializing_if = "Option::is_none")]
    count: Option<u32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    stride: Option<u32>,
    // A struct member's (or an array of structs' element's) own members.
    members: Vec<Member>,
}

// DXC names a stage input variable `in.var.<SEMANTIC>`, which naga keeps as the entry point's argument name.
const INPUT_PREFIX: &str = "in.var.";

fn type_string(module: &naga::Module, ty: naga::Handle<naga::Type>) -> String {
    module.to_ctx().type_to_string(ty)
}

fn view_dimension(dim: naga::ImageDimension, arrayed: bool) -> &'static str {
    match (dim, arrayed) {
        (naga::ImageDimension::D1, _) => "1d",
        (naga::ImageDimension::D2, false) => "2d",
        (naga::ImageDimension::D2, true) => "2d-array",
        (naga::ImageDimension::D3, _) => "3d",
        (naga::ImageDimension::Cube, false) => "cube",
        (naga::ImageDimension::Cube, true) => "cube-array",
    }
}

// naga models no row-major matrices: it reads DXC's (HLSL column-major is SPIR-V row-major) as the transposed type and transposes each load, which sizes a non-square matrix wrong; square ones come out right. See ARCHITECTURE.md "Shaders".
fn refuse_non_square(
    module: &naga::Module,
    ty: naga::Handle<naga::Type>,
    what: &str,
) -> Result<(), String> {
    match module.types[ty].inner {
        naga::TypeInner::Matrix { columns, rows, .. } if columns as u8 != rows as u8 => {
            Err(format!(
                "{what} is a non-square matrix ({}), which the shader build can't lay out correctly; use a square one",
                type_string(module, ty)
            ))
        }
        naga::TypeInner::Array { base, .. } => refuse_non_square(module, base, what),
        _ => Ok(()),
    }
}

fn struct_members(
    module: &naga::Module,
    ty: naga::Handle<naga::Type>,
    owner: &str,
) -> Result<Vec<Member>, String> {
    let naga::TypeInner::Struct { ref members, .. } = module.types[ty].inner else {
        return Ok(Vec::new());
    };
    members
        .iter()
        .map(|member| {
            let name = member.name.clone().ok_or_else(|| {
                format!(
                    "{owner} has a member at offset {} with no name",
                    member.offset
                )
            })?;
            let path = format!("{owner}.{name}");
            refuse_non_square(module, member.ty, &path)?;
            let (count, stride, nested) = match module.types[member.ty].inner {
                naga::TypeInner::Array { base, size, stride } => {
                    let naga::ArraySize::Constant(count) = size else {
                        return Err(format!(
                            "{path} is a runtime-sized array, which a uniform buffer can't hold"
                        ));
                    };
                    (
                        Some(count.get()),
                        Some(stride),
                        struct_members(module, base, &path)?,
                    )
                }
                _ => (None, None, struct_members(module, member.ty, &path)?),
            };
            Ok(Member {
                name,
                offset: member.offset,
                size: module.types[member.ty].inner.size(module.to_ctx()),
                ty: type_string(module, member.ty),
                count,
                stride,
                members: nested,
            })
        })
        .collect()
}

fn resource_kind(
    module: &naga::Module,
    global: &naga::GlobalVariable,
    name: &str,
) -> Result<ResourceKind, String> {
    let inner = &module.types[global.ty].inner;
    Ok(match (global.space, inner) {
        (naga::AddressSpace::Uniform, _) => ResourceKind::Uniform {
            size: inner.size(module.to_ctx()),
            members: struct_members(module, global.ty, name)?,
        },
        (naga::AddressSpace::Storage { access }, _) => ResourceKind::Storage {
            read_only: !access.contains(naga::StorageAccess::STORE),
        },
        (
            naga::AddressSpace::Handle,
            &naga::TypeInner::Image {
                dim,
                arrayed,
                class,
            },
        ) => match class {
            naga::ImageClass::Sampled { kind, multi } => ResourceKind::Texture {
                sample_type: match kind {
                    naga::ScalarKind::Float => "float",
                    naga::ScalarKind::Sint => "sint",
                    naga::ScalarKind::Uint => "uint",
                    other => {
                        return Err(format!(
                            "texture '{name}' samples {other:?} values, which WebGPU has no texture for"
                        ));
                    }
                },
                view_dimension: view_dimension(dim, arrayed),
                multisampled: multi,
            },
            naga::ImageClass::Depth { multi } => ResourceKind::Texture {
                sample_type: "depth",
                view_dimension: view_dimension(dim, arrayed),
                multisampled: multi,
            },
            naga::ImageClass::Storage { format, access } => ResourceKind::StorageTexture {
                format: naga::common::wgsl::ToWgsl::to_wgsl(format),
                access: match (
                    access.contains(naga::StorageAccess::LOAD),
                    access.contains(naga::StorageAccess::STORE),
                ) {
                    (true, true) => "read-write",
                    (true, false) => "read-only",
                    _ => "write-only",
                },
                view_dimension: view_dimension(dim, arrayed),
            },
            naga::ImageClass::External => {
                return Err(format!(
                    "texture '{name}' is an external texture, which HLSL can't declare"
                ));
            }
        },
        // naga infers a comparison sampler, like a depth texture, from its use with a comparing sample, so an unused one reads as filtering.
        (naga::AddressSpace::Handle, &naga::TypeInner::Sampler { comparison }) => {
            ResourceKind::Sampler { comparison }
        }
        _ => {
            return Err(format!(
                "resource '{name}' is of a kind the reflection doesn't describe ({})",
                type_string(module, global.ty)
            ));
        }
    })
}

fn reflect_resources(module: &naga::Module) -> Result<Vec<Resource>, String> {
    let mut resources = Vec::new();
    for (_, global) in module.global_variables.iter() {
        let Some(ref binding) = global.binding else {
            continue;
        };
        let name = global.name.clone().ok_or_else(|| {
            format!(
                "the resource at group {} binding {} has no name",
                binding.group, binding.binding
            )
        })?;
        resources.push(Resource {
            kind: resource_kind(module, global, &name)?,
            name,
            group: binding.group,
            binding: binding.binding,
        });
    }
    resources.sort_by_key(|resource| (resource.group, resource.binding));
    // Each register class owns a 16-binding range of its space (shadergen's DXC_FLAGS), so register 16 of one class can land on register 0 of the next; DXC doesn't notice, and the provider would only refuse the pipeline at runtime.
    for pair in resources.windows(2) {
        if (pair[0].group, pair[0].binding) == (pair[1].group, pair[1].binding) {
            return Err(format!(
                "resources '{}' and '{}' both bind to group {} binding {}: each register class (b, t, s, u) has registers 0-15 per space",
                pair[0].name, pair[1].name, pair[0].group, pair[0].binding
            ));
        }
    }
    Ok(resources)
}

// "TEXCOORD1" -> ("TEXCOORD", 1), "position" -> ("POSITION", 0): HLSL's own reading of a semantic.
fn split_semantic(text: &str) -> (String, u32) {
    let name = text.trim_end_matches(|c: char| c.is_ascii_digit());
    let index = text[name.len()..].parse().unwrap_or(0);
    (name.to_ascii_uppercase(), index)
}

fn reflect_entry_points(
    module: &naga::Module,
    info: &ModuleInfo,
) -> Result<Vec<EntryPoint>, String> {
    let mut entry_points = Vec::new();
    for (index, entry) in module.entry_points.iter().enumerate() {
        let mut inputs = Vec::new();
        if entry.stage == naga::ShaderStage::Vertex {
            for argument in &entry.function.arguments {
                let location = match argument.binding {
                    Some(naga::Binding::Location { location, .. }) => location,
                    // Builtins (SV_VertexID and the like) come from the pipeline, not a mesh.
                    Some(naga::Binding::BuiltIn(_)) => continue,
                    None => {
                        return Err(format!(
                            "vertex entry point '{}' has an input with no binding",
                            entry.name
                        ));
                    }
                };
                let name = argument.name.as_deref().unwrap_or("");
                let semantic = name.strip_prefix(INPUT_PREFIX).ok_or_else(|| format!("vertex entry point '{}': input at location {location} is named '{name}', not DXC's {INPUT_PREFIX}<SEMANTIC>, so its semantic is unknown", entry.name))?;
                let (semantic, semantic_index) = split_semantic(semantic);
                inputs.push(VertexInput {
                    semantic,
                    index: semantic_index,
                    location,
                    ty: type_string(module, argument.ty),
                });
            }
            inputs.sort_by_key(|input| input.location);
        }
        let usage = info.get_entry_point(index);
        let mut resources = Vec::new();
        for (handle, global) in module.global_variables.iter() {
            if global.binding.is_some() && !usage[handle].is_empty() {
                resources.push(global.name.clone().ok_or_else(|| {
                    format!("entry point '{}' uses an unnamed resource", entry.name)
                })?);
            }
        }
        resources.sort();
        entry_points.push(EntryPoint {
            name: entry.name.clone(),
            stage: stage_name(entry.stage),
            inputs,
            resources,
        });
    }
    Ok(entry_points)
}

fn stage_name(stage: naga::ShaderStage) -> &'static str {
    match stage {
        naga::ShaderStage::Vertex => "vertex",
        naga::ShaderStage::Fragment => "fragment",
        naga::ShaderStage::Compute => "compute",
        // Mesh and task stages have no WebGPU equivalent, and DXC emits them only for profiles shadergen never passes.
        other => panic!(
            "naga produced a {other:?} entry point, which shadergen's DXC flags cannot request"
        ),
    }
}

fn compile(spirv: &[u8]) -> Result<Outcome, String> {
    let options = spv::Options {
        // HLSL is authored in WebGPU's clip space (y-up) and DXC is never asked to invert it, so the SPIR-V already holds WebGPU coordinates; naga's default flip would turn every shader upside down. See ARCHITECTURE.md "Shaders".
        adjust_coordinate_space: false,
        ..spv::Options::default()
    };
    let module = spv::parse_u8_slice(spirv, &options)
        .map_err(|error| format!("naga could not read DXC's SPIR-V: {error}"))?;
    let info = Validator::new(ValidationFlags::all(), Capabilities::default())
        .validate(&module)
        .map_err(|error| format!("naga rejected the module: {}", error.as_inner()))?;
    compile_module(&module, &info)
}

/// The WGSL and reflection of a module naga read from DXC's SPIR-V and validated.
fn compile_module(module: &naga::Module, info: &ModuleInfo) -> Result<Outcome, String> {
    let text = wgsl::write_string(module, info, wgsl::WriterFlags::empty())
        .map_err(|error| format!("naga could not write WGSL: {error}"))?;
    // The provider parses and validates this text at runtime; doing both here with the same naga turns a writer bug into a build error rather than a log record at pipeline creation.
    let provided = naga::front::wgsl::parse_str(&text).map_err(|error| {
        format!(
            "naga's own WGSL output does not parse: {}",
            error.emit_to_string(&text)
        )
    })?;
    let provided_info = Validator::new(ValidationFlags::all(), Capabilities::default())
        .validate(&provided)
        .map_err(|error| {
            format!(
                "naga's own WGSL output does not validate: {}",
                error.as_inner()
            )
        })?;
    let mut entry_points = reflect_entry_points(module, info)?;
    // Reflection reads DXC's module, whose argument names carry the semantics, but the provider looks entry points up by the names the WGSL writer gave them, which differ where a name ends in a digit (`vs2` becomes `vs2_`); the writer keeps their order.
    for (entry, written) in entry_points.iter_mut().zip(&provided.entry_points) {
        entry.name = written.name.clone();
    }
    Ok(Outcome::Compiled {
        warnings: vulkan_layout_warnings(&provided, &provided_info)?,
        wgsl: text,
        entry_points,
        resources: reflect_resources(module)?,
    })
}

// The SPIR-V words vulkan_layout_warnings reads (SPIR-V spec, section 3).
const OP_NAME: u32 = 5;
const OP_TYPE_ARRAY: u32 = 28;
const OP_TYPE_RUNTIME_ARRAY: u32 = 29;
const OP_TYPE_STRUCT: u32 = 30;
const OP_TYPE_POINTER: u32 = 32;
const OP_VARIABLE: u32 = 59;
const OP_DECORATE: u32 = 71;
const OP_MEMBER_DECORATE: u32 = 72;
const DECORATION_ARRAY_STRIDE: u32 = 6;
const DECORATION_MATRIX_STRIDE: u32 = 7;
const DECORATION_OFFSET: u32 = 35;
const STORAGE_CLASS_PRIVATE: u32 = 6;
const STORAGE_CLASS_FUNCTION: u32 = 7;

/// The provider's naga (29.0.3) gives every struct and array type explicit layout (Offset, ArrayStride, MatrixStride), which Vulkan forbids from SPIR-V 1.5 on for the types of Function and Private variables (VUID-StandaloneSpirv-None-10684, gfx-rs/wgpu#7696); drivers accept it so far, and wgpu silences the validation layer's report. So for each entry point this writes the SPIR-V the provider's Vulkan backend will (wgpu-hal 29.0.3's options for a Vulkan 1.3 device, src/vulkan/adapter.rs naga_options, minus what can't add a variable) and names, as a warning, the Function and Private variables whose type carries layout: a local or static struct or array, or an array naga spilled to a local to index at run time. Workgroup variables (HLSL groupshared) are left out on purpose, though equally invalid: HLSL has no other way to write them. See WAITING.md "naga: explicit layout on local and groupshared variables' types".
fn vulkan_layout_warnings(module: &naga::Module, info: &ModuleInfo) -> Result<Vec<String>, String> {
    use naga::back::spv as spv_out;
    let options = spv_out::Options {
        lang_version: (1, 6),
        // DEBUG for OpName, so a warning can name what naga kept of the variable's name.
        flags: spv_out::WriterFlags::DEBUG
            | spv_out::WriterFlags::LABEL_VARYINGS
            | spv_out::WriterFlags::FORCE_POINT_SIZE,
        bounds_check_policies: naga::proc::BoundsCheckPolicies {
            index: naga::proc::BoundsCheckPolicy::Restrict,
            buffer: naga::proc::BoundsCheckPolicy::Restrict,
            image_load: naga::proc::BoundsCheckPolicy::Restrict,
            binding_array: naga::proc::BoundsCheckPolicy::Unchecked,
        },
        ..spv_out::Options::default()
    };
    let mut warnings = Vec::new();
    for entry in &module.entry_points {
        // As the provider does before writing a pipeline's SPIR-V; the build passes no constants, so overrides take their defaults.
        let (resolved, resolved_info) = naga::back::pipeline_constants::process_overrides(
            module,
            info,
            Some((entry.stage, &entry.name)),
            &naga::back::PipelineConstants::default(),
        )
        .map_err(|error| {
            format!(
                "entry point '{}': naga could not resolve its overrides for the Vulkan check: {error}",
                entry.name
            )
        })?;
        let pipeline = spv_out::PipelineOptions {
            shader_stage: entry.stage,
            entry_point: entry.name.clone(),
        };
        let words = spv_out::write_vec(&resolved, &resolved_info, &options, Some(&pipeline))
            .map_err(|error| {
                format!(
                    "entry point '{}': naga could not write the SPIR-V the Vulkan check reads: {error}",
                    entry.name
                )
            })?;
        let variables = layout_bearing_variables(&words);
        if variables.is_empty() {
            continue;
        }
        let named: Vec<String> = variables
            .iter()
            .flatten()
            .map(|name| format!("`{name}`"))
            .collect();
        let unnamed = variables.iter().filter(|name| name.is_none()).count();
        let mut which = named.join(", ");
        if unnamed > 0 {
            which += &format!(
                "{}{unnamed} unnamed",
                if which.is_empty() { "" } else { " and " }
            );
        }
        warnings.push(format!(
            "[PLACEHOLDER-COPY: entry point '{}' keeps a struct or array in a local or static variable, or indexes an array with a value known only at run time (naga's variables: {which}). On desktop Vulkan the provider compiles that to SPIR-V Vulkan forbids (explicit layout on a Function or Private variable's type, gfx-rs/wgpu#7696): drivers accept it today, but a stricter one could refuse the shader. A constant table can move into a cbuffer.]",
            entry.name
        ));
    }
    Ok(warnings)
}

/// The Function and Private variables of a SPIR-V module whose type carries explicit layout, through its members or elements, by their OpName if any, in declaration order.
fn layout_bearing_variables(words: &[u32]) -> Vec<Option<String>> {
    use std::collections::{HashMap, HashSet};
    let mut names: HashMap<u32, String> = HashMap::new();
    let mut laid_out: HashSet<u32> = HashSet::new();
    let mut parts: HashMap<u32, Vec<u32>> = HashMap::new();
    let mut pointees: HashMap<u32, u32> = HashMap::new();
    let mut variables: Vec<(u32, u32)> = Vec::new();
    // Past the five-word header, each instruction's first word is its word count above its opcode.
    let mut at = 5;
    while at < words.len() {
        let count = (words[at] >> 16) as usize;
        assert!(
            count > 0,
            "naga wrote a SPIR-V instruction of no words at word {at}"
        );
        let operands = &words[at + 1..at + count];
        match words[at] & 0xffff {
            OP_NAME => {
                let bytes: Vec<u8> = operands[1..]
                    .iter()
                    .flat_map(|word| word.to_le_bytes())
                    .collect();
                let end = bytes
                    .iter()
                    .position(|&byte| byte == 0)
                    .unwrap_or(bytes.len());
                names.insert(
                    operands[0],
                    String::from_utf8_lossy(&bytes[..end]).into_owned(),
                );
            }
            OP_DECORATE if operands[1] == DECORATION_ARRAY_STRIDE => {
                laid_out.insert(operands[0]);
            }
            OP_MEMBER_DECORATE
                if matches!(operands[2], DECORATION_OFFSET | DECORATION_MATRIX_STRIDE) =>
            {
                laid_out.insert(operands[0]);
            }
            OP_TYPE_STRUCT => {
                parts.insert(operands[0], operands[1..].to_vec());
            }
            OP_TYPE_ARRAY | OP_TYPE_RUNTIME_ARRAY => {
                parts.insert(operands[0], vec![operands[1]]);
            }
            OP_TYPE_POINTER => {
                pointees.insert(operands[0], operands[2]);
            }
            OP_VARIABLE
                if matches!(operands[2], STORAGE_CLASS_FUNCTION | STORAGE_CLASS_PRIVATE) =>
            {
                variables.push((operands[1], operands[0]));
            }
            _ => {}
        }
        at += count;
    }
    // Types are declared before use, so this recursion ends.
    fn carries_layout(ty: u32, laid_out: &HashSet<u32>, parts: &HashMap<u32, Vec<u32>>) -> bool {
        laid_out.contains(&ty)
            || parts.get(&ty).is_some_and(|members| {
                members
                    .iter()
                    .any(|&member| carries_layout(member, laid_out, parts))
            })
    }
    variables
        .into_iter()
        .filter(|(_, pointer)| {
            pointees
                .get(pointer)
                .is_some_and(|&pointee| carries_layout(pointee, &laid_out, &parts))
        })
        .map(|(id, _)| names.get(&id).cloned())
        .collect()
}

fn outcome(spirv: &[u8]) -> Outcome {
    // naga panics on some SPIR-V it can't handle (a Texture2DArray<uint>.Load, for one), and a panic would take every other file's outcome down with it; caught, it is attributed to the file like any other failure. The default hook has already printed it to stderr.
    match std::panic::catch_unwind(|| compile(spirv)) {
        Ok(result) => result.unwrap_or_else(|error| Outcome::Failed { error }),
        Err(payload) => {
            let message = payload
                .downcast_ref::<&str>()
                .map(|text| text.to_string())
                .or_else(|| payload.downcast_ref::<String>().cloned())
                .unwrap_or_else(|| "no message".to_string());
            Outcome::Failed {
                error: format!("naga panicked reading DXC's SPIR-V: {message}"),
            }
        }
    }
}

fn main() -> ExitCode {
    let paths: Vec<String> = std::env::args().skip(1).collect();
    if paths.is_empty() {
        eprintln!("usage: buckminster-shader-compile <module.spv>...");
        return ExitCode::FAILURE;
    }
    let mut outcomes = Vec::with_capacity(paths.len());
    for path in &paths {
        match std::fs::read(path) {
            Ok(bytes) => outcomes.push(outcome(&bytes)),
            Err(error) => {
                eprintln!("Error: buckminster-shader-compile: cannot read {path}: {error}");
                return ExitCode::FAILURE;
            }
        }
    }
    let json = serde_json::to_string(&Output { outcomes })
        .expect("the outcome list is plain strings and always serializes");
    println!("{json}");
    ExitCode::SUCCESS
}

#[cfg(test)]
mod tests {
    use super::*;

    // Valid SPIR-V needs DXC, so end-to-end conversion is covered by tools/lib/shadergen_test.py and the golden tests; reflection reads a committed fixture (tests/reflect.hlsl says how to regenerate it). This pins the failure arm's shape.
    #[buckminster_test_support::test]
    fn garbage_is_a_failure_outcome_not_a_panic() {
        let Outcome::Failed { error } = outcome(&[1, 2, 3, 4, 5, 6, 7, 8]) else {
            panic!("garbage bytes must not compile");
        };
        assert!(
            error.contains("SPIR-V"),
            "the error should say which step failed: {error}"
        );
    }

    // An entry point is reported under the name the WGSL gives it, which the provider looks it up by, not under DXC's.
    #[buckminster_test_support::test]
    fn entry_points_are_named_as_the_wgsl_names_them() {
        let mut module = naga::front::wgsl::parse_str(
            "@fragment fn fs() -> @location(0) vec4<f32> { return vec4<f32>(1.0); }\n@compute @workgroup_size(1) fn cs() {}\n",
        )
        .expect("the test's WGSL parses");
        // As DXC names HLSL's `fs2` and `cs3`.
        module.entry_points[0].name = "fs2".to_string();
        module.entry_points[1].name = "cs3".to_string();
        let info = Validator::new(ValidationFlags::all(), Capabilities::default())
            .validate(&module)
            .expect("the module validates");
        let Outcome::Compiled {
            wgsl, entry_points, ..
        } = compile_module(&module, &info).expect("the module compiles")
        else {
            panic!("compile_module returns a compiled outcome");
        };
        let names: Vec<&str> = entry_points
            .iter()
            .map(|entry| entry.name.as_str())
            .collect();
        for name in &names {
            assert!(
                wgsl.contains(&format!("fn {name}(")),
                "{name} isn't an entry point of:\n{wgsl}"
            );
        }
        assert_ne!(
            names,
            ["fs2", "cs3"],
            "the writer renamed neither, so this test no longer covers a rename"
        );
    }

    fn layout_warnings(wgsl: &str) -> Vec<String> {
        let module = naga::front::wgsl::parse_str(wgsl).expect("the test's WGSL parses");
        let info = Validator::new(ValidationFlags::all(), Capabilities::default())
            .validate(&module)
            .expect("the test's WGSL validates");
        vulkan_layout_warnings(&module, &info).expect("the check runs")
    }

    // A fragment entry point around a body, with structs no buffer uses.
    fn fragment(body: &str) -> String {
        format!(
            "struct Pair {{ a: f32, b: f32 }}\nstruct Holder {{ items: array<f32, 4> }}\n@fragment fn fs(@builtin(position) at: vec4<f32>) -> @location(0) vec4<f32> {{\n{body}\n}}\n"
        )
    }

    // Also the WAITING.md tripwire ("naga: explicit layout on local and groupshared variables' types"): it fails once the provider's naga stops decorating a type only locals use (gfx-rs/wgpu#11034 or #11173).
    #[buckminster_test_support::test]
    fn a_local_struct_warns_naming_its_entry_point_and_variable() {
        let warnings = layout_warnings(&fragment(
            "var pair: Pair;\npair.a = at.x;\nreturn vec4<f32>(pair.a);",
        ));
        assert_eq!(warnings.len(), 1, "{warnings:?}");
        assert!(
            warnings[0].contains("'fs'") && warnings[0].contains("`pair`"),
            "{warnings:?}"
        );
    }

    #[buckminster_test_support::test]
    fn a_local_array_and_a_struct_holding_one_warn() {
        assert_eq!(
            layout_warnings(&fragment(
                "var items: array<f32, 4>;\nitems[1] = at.x;\nreturn vec4<f32>(items[1]);"
            ))
            .len(),
            1
        );
        assert_eq!(
            layout_warnings(&fragment(
                "var holder: Holder;\nholder.items[1] = at.x;\nreturn vec4<f32>(holder.items[1]);"
            ))
            .len(),
            1
        );
    }

    #[buckminster_test_support::test]
    fn a_private_struct_warns() {
        let wgsl = "struct Pair { a: f32, b: f32 }\nvar<private> kept: Pair;\n@fragment fn fs(@builtin(position) at: vec4<f32>) -> @location(0) vec4<f32> {\nkept.a = at.x;\nreturn vec4<f32>(kept.a);\n}\n";
        assert_eq!(layout_warnings(wgsl).len(), 1);
    }

    // naga spills an array value to a local of its own to index it at run time, which no WGSL var shows and which has no name.
    #[buckminster_test_support::test]
    fn an_array_value_warns_only_when_indexed_at_run_time() {
        let table = "let table = array<f32, 4>(0.1, 0.2, 0.3, 0.4);";
        let warnings = layout_warnings(&fragment(&format!(
            "{table}\nreturn vec4<f32>(table[u32(at.x) % 4u]);"
        )));
        assert_eq!(warnings.len(), 1, "{warnings:?}");
        assert!(warnings[0].contains("1 unnamed"), "{warnings:?}");
        assert_eq!(
            layout_warnings(&fragment(&format!("{table}\nreturn vec4<f32>(table[2]);"))),
            Vec::<String>::new()
        );
    }

    #[buckminster_test_support::test]
    fn values_and_buffers_pass() {
        assert_eq!(
            layout_warnings(&fragment(
                "let pair = Pair(at.x, at.y);\nreturn vec4<f32>(pair.a + pair.b);"
            )),
            Vec::<String>::new()
        );
        let read = "struct Pair { a: f32, b: f32 }\n@group(0) @binding(0) var<uniform> pairs: Pair;\n@fragment fn fs() -> @location(0) vec4<f32> {\nlet copy = pairs;\nreturn vec4<f32>(copy.a + pairs.b);\n}\n";
        assert_eq!(layout_warnings(read), Vec::<String>::new());
    }

    // A type a buffer shares with a local keeps its layout under #11034 too; only a fix like #11173's (an undecorated copy of the type) clears this one.
    #[buckminster_test_support::test]
    fn a_local_copy_of_a_buffers_struct_warns() {
        let wgsl = "struct Pair { a: f32, b: f32 }\n@group(0) @binding(0) var<uniform> pairs: Pair;\n@fragment fn fs(@builtin(position) at: vec4<f32>) -> @location(0) vec4<f32> {\nvar copy = pairs;\ncopy.a = at.x;\nreturn vec4<f32>(copy.a);\n}\n";
        assert_eq!(layout_warnings(wgsl).len(), 1);
    }

    // Workgroup variables are equally invalid but pass on purpose: HLSL's groupshared has no other form. A naga fix that covers them shows here.
    #[buckminster_test_support::test]
    fn a_workgroup_array_passes() {
        let wgsl = "var<workgroup> shared_items: array<f32, 64>;\n@compute @workgroup_size(64) fn cs(@builtin(local_invocation_index) i: u32) {\nshared_items[i] = f32(i);\n}\n";
        assert_eq!(layout_warnings(wgsl), Vec::<String>::new());
    }

    // Written per entry point, as the provider writes per pipeline: a helper counts only under the entry points that call it.
    #[buckminster_test_support::test]
    fn a_helper_warns_only_under_the_entry_points_that_call_it() {
        let wgsl = "struct Pair { a: f32, b: f32 }\nfn helper(x: f32) -> f32 {\nvar pair: Pair;\npair.a = x;\nreturn pair.a;\n}\nfn unused(x: f32) -> f32 {\nvar pair: Pair;\npair.b = x;\nreturn pair.b;\n}\n@fragment fn calls() -> @location(0) vec4<f32> { return vec4<f32>(helper(1.0)); }\n@fragment fn plain() -> @location(0) vec4<f32> { return vec4<f32>(1.0); }\n";
        let warnings = layout_warnings(wgsl);
        assert_eq!(warnings.len(), 1, "{warnings:?}");
        assert!(warnings[0].contains("'calls'"), "{warnings:?}");
    }

    #[buckminster_test_support::test]
    fn a_module_with_an_override_is_checked_at_its_default() {
        let wgsl = "override scale: f32 = 2.0;\nstruct Pair { a: f32, b: f32 }\n@fragment fn fs() -> @location(0) vec4<f32> {\nvar pair: Pair;\npair.a = scale;\nreturn vec4<f32>(pair.a);\n}\n";
        assert_eq!(layout_warnings(wgsl).len(), 1);
    }

    // naga 29.0.3 decorates every struct and array, so only hand-built words reach a type whose layout is all inside it, as once naga decorates only what buffers use: a local struct, undecorated itself, holding an array type a buffer also uses.
    #[buckminster_test_support::test]
    fn layout_inside_an_undecorated_type_counts() {
        let instruction = |opcode: u32, operands: &[u32]| {
            let mut words = vec![((operands.len() as u32 + 1) << 16) | opcode];
            words.extend_from_slice(operands);
            words
        };
        let (float, array, length, wrapper, pointer, variable, buffer_pointer, buffer) =
            (1, 2, 3, 4, 5, 6, 7, 8);
        let words: Vec<u32> = [
            vec![0x0723_0203, 0x0001_0600, 0, 9, 0],
            instruction(OP_DECORATE, &[array, DECORATION_ARRAY_STRIDE, 4]),
            instruction(OP_TYPE_ARRAY, &[array, float, length]),
            instruction(OP_TYPE_STRUCT, &[wrapper, array]),
            instruction(OP_TYPE_POINTER, &[pointer, STORAGE_CLASS_FUNCTION, wrapper]),
            instruction(OP_VARIABLE, &[pointer, variable, STORAGE_CLASS_FUNCTION]),
            // A uniform buffer's variable, which must carry layout, is no finding.
            instruction(OP_TYPE_POINTER, &[buffer_pointer, 2, array]),
            instruction(OP_VARIABLE, &[buffer_pointer, buffer, 2]),
        ]
        .concat();
        assert_eq!(layout_bearing_variables(&words), vec![None]);
    }

    // The reflection JSON is the contract shadergen parses, so the fixture's whole outcome is pinned exactly (minus the WGSL text, which is naga's business): field names, the kind vocabulary, std140 offsets, register bindings, semantic normalization, struct inputs flattened, unused resources and inputs kept.
    #[buckminster_test_support::test]
    fn fixture_reflection_matches_the_snapshot() {
        let mut actual = serde_json::to_value(outcome(include_bytes!("../tests/reflect.spv")))
            .expect("the outcome serializes");
        let object = actual.as_object_mut().expect("an outcome is an object");
        assert!(
            object.remove("wgsl").is_some(),
            "the fixture must compile: {object:?}"
        );
        let expected: serde_json::Value =
            serde_json::from_str(include_str!("../tests/reflect.json"))
                .expect("the snapshot parses");
        assert!(
            actual == expected,
            "reflection differs from tests/reflect.json; if the change is intended, replace the file with:\n{}",
            serde_json::to_string_pretty(&actual).expect("serializes")
        );
    }

    #[buckminster_test_support::test]
    fn semantics_read_as_hlsl_reads_them() {
        assert_eq!(split_semantic("texcoord"), ("TEXCOORD".to_string(), 0));
        assert_eq!(split_semantic("TEXCOORD12"), ("TEXCOORD".to_string(), 12));
        assert_eq!(split_semantic("Color0"), ("COLOR".to_string(), 0));
    }

    fn wgsl_module(text: &str) -> naga::Module {
        naga::front::wgsl::parse_str(text).expect("the WGSL parses")
    }

    #[buckminster_test_support::test]
    fn two_resources_on_one_binding_are_refused() {
        let module = wgsl_module(
            "@group(0) @binding(16) var a: texture_2d<f32>;\n@group(0) @binding(16) var b: sampler;\n",
        );
        let Err(error) = reflect_resources(&module) else {
            panic!("a binding collision must be refused");
        };
        assert!(
            error.contains("'a'") && error.contains("'b'") && error.contains("binding 16"),
            "the error should name both resources and the binding: {error}"
        );
    }

    #[buckminster_test_support::test]
    fn non_square_matrices_are_refused() {
        let module = wgsl_module(
            "struct Params { tilt: array<mat3x4<f32>, 2> }\n@group(0) @binding(0) var<uniform> params: Params;\n",
        );
        let Err(error) = reflect_resources(&module) else {
            panic!("a non-square matrix must be refused");
        };
        assert!(
            error.contains("params.tilt") && error.contains("non-square"),
            "the error should name the member: {error}"
        );
    }
}
