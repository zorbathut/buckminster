//! GPU validation: the backend's own checks under wgpu (the Vulkan validation layer, D3D12's debug layer), switched on for a whole process by `BUCKMINSTER_GPU_VALIDATION`, which the tooling sets for what it runs. Their messages reach the log through wgpu-native's (wgpulog). Metal's validation isn't wgpu's to switch: it reads MTL_DEBUG_LAYER from the environment at process start. ARCHITECTURE.md "GPU validation".

use std::sync::OnceLock;

use buckminster_webgpu_sys::wgpu_native as wgn;

/// The variable that switches GPU validation on, read once per process.
pub(crate) const ENV: &str = "BUCKMINSTER_GPU_VALIDATION";

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub(crate) enum GpuValidation {
    Off,
    /// The backend's API validation: every call checked on the CPU as it's made.
    On,
    /// On, plus shaders instrumented to check their own accesses on the GPU (Vulkan's GPU-assisted validation, D3D12's GPU-based validation): much slower.
    GpuAssisted,
}

impl GpuValidation {
    /// The level a value of ENV names, unset being off. An unknown value is refused rather than read as off, so a misspelling can't quietly test unvalidated.
    pub(crate) fn from_env_value(value: Option<&str>) -> Result<GpuValidation, String> {
        match value {
            None | Some("off") => Ok(GpuValidation::Off),
            Some("on") => Ok(GpuValidation::On),
            Some("gpu-assisted") => Ok(GpuValidation::GpuAssisted),
            Some(other) => Err(format!(
                "{ENV} is '{other}'; it takes off, on or gpu-assisted"
            )),
        }
    }

    /// This process's level, read from ENV the first time it's asked for: the Vulkan loader and Metal read the environment once per process too, so a level that changed midway would disagree with them.
    pub(crate) fn process() -> Result<GpuValidation, String> {
        static LEVEL: OnceLock<Result<GpuValidation, String>> = OnceLock::new();
        LEVEL
            .get_or_init(|| match std::env::var(ENV) {
                Ok(value) => GpuValidation::from_env_value(Some(&value)),
                Err(std::env::VarError::NotPresent) => GpuValidation::from_env_value(None),
                Err(std::env::VarError::NotUnicode(value)) => {
                    Err(format!("{ENV} is not valid Unicode: {value:?}"))
                }
            })
            .clone()
    }

    /// wgpu-native's instance flags for this level. Debug rides with validation, since it names objects in the backend, which the layers' messages quote.
    pub(crate) fn instance_flags(self) -> wgn::WGPUInstanceFlag {
        let validation = wgn::WGPUInstanceFlag_Debug | wgn::WGPUInstanceFlag_Validation;
        wgn::WGPUInstanceFlag_Default
            | match self {
                GpuValidation::Off => wgn::WGPUInstanceFlag_Empty,
                GpuValidation::On => validation,
                GpuValidation::GpuAssisted => validation | wgn::WGPUInstanceFlag_GPUBasedValidation,
            }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[buckminster_test_support::test]
    fn env_values_name_their_levels() {
        assert_eq!(GpuValidation::from_env_value(None), Ok(GpuValidation::Off));
        assert_eq!(
            GpuValidation::from_env_value(Some("off")),
            Ok(GpuValidation::Off)
        );
        assert_eq!(
            GpuValidation::from_env_value(Some("on")),
            Ok(GpuValidation::On)
        );
        assert_eq!(
            GpuValidation::from_env_value(Some("gpu-assisted")),
            Ok(GpuValidation::GpuAssisted)
        );
    }

    #[buckminster_test_support::test]
    fn unknown_env_values_are_refused() {
        for value in ["", "1", "true", "On", "gpu"] {
            assert!(
                GpuValidation::from_env_value(Some(value)).is_err(),
                "{value:?} was accepted"
            );
        }
    }

    #[buckminster_test_support::test]
    fn each_level_adds_to_the_one_below() {
        let off = GpuValidation::Off.instance_flags();
        let on = GpuValidation::On.instance_flags();
        let assisted = GpuValidation::GpuAssisted.instance_flags();
        assert_eq!(off, wgn::WGPUInstanceFlag_Default);
        assert_eq!(
            on & wgn::WGPUInstanceFlag_Validation,
            wgn::WGPUInstanceFlag_Validation
        );
        assert_eq!(on & off, off);
        assert_eq!(assisted & on, on);
        assert_eq!(
            assisted & wgn::WGPUInstanceFlag_GPUBasedValidation,
            wgn::WGPUInstanceFlag_GPUBasedValidation
        );
        assert_eq!(on & wgn::WGPUInstanceFlag_GPUBasedValidation, 0);
    }
}
