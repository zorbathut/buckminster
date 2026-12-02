//! buckminster-shader-compile: the Naga half of the shader build (tools/lib/shadergen.py runs DXC, then this). Reads each SPIR-V module named on the command line and prints one JSON object to stdout, whose `outcomes` array holds one element per input in order: the WGSL plus its entry points, or the reason that input failed. A per-input failure is data, so shadergen can attribute it to the HLSL file it came from; only usage and I/O errors exit nonzero.

use std::process::ExitCode;

use naga::back::wgsl;
use naga::front::spv;
use naga::valid::{Capabilities, ValidationFlags, Validator};
use serde::Serialize;

#[derive(Serialize)]
#[serde(untagged)]
enum Outcome {
    Compiled {
        wgsl: String,
        entry_points: Vec<EntryPoint>,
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

fn compile(spirv: &[u8]) -> Result<(String, Vec<EntryPoint>), String> {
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
    let text = wgsl::write_string(&module, &info, wgsl::WriterFlags::empty())
        .map_err(|error| format!("naga could not write WGSL: {error}"))?;
    // The provider parses this text at runtime; parsing it here with the same naga turns a writer bug into a build error rather than a log record at pipeline creation.
    naga::front::wgsl::parse_str(&text).map_err(|error| {
        format!(
            "naga's own WGSL output does not parse: {}",
            error.emit_to_string(&text)
        )
    })?;
    let entry_points = module
        .entry_points
        .iter()
        .map(|entry| EntryPoint {
            name: entry.name.clone(),
            stage: stage_name(entry.stage),
        })
        .collect();
    Ok((text, entry_points))
}

fn outcome(spirv: &[u8]) -> Outcome {
    match compile(spirv) {
        Ok((wgsl, entry_points)) => Outcome::Compiled { wgsl, entry_points },
        Err(error) => Outcome::Failed { error },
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

    // Valid SPIR-V needs DXC, so end-to-end conversion is covered by tools/lib/shadergen_test.py; this pins the failure arm's shape.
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
}
