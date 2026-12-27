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

    /// Validation is live wherever a validating run renders: the layers it turns on are where this process's loader looks, or on macOS, Metal's switch is set. wgpu asks for the Vulkan layer and D3D12's debug layer itself, but reports a missing one only at Debug, which the log never sees, so a run whose environment lost the layer would otherwise pass unvalidated.
    #[buckminster_test_support::test]
    fn the_validation_layers_are_reachable_when_validating() {
        if GpuValidation::process() == Ok(GpuValidation::Off) {
            return;
        }
        assert!(
            GpuValidation::process().is_ok(),
            "{ENV} is unreadable: {:?}",
            GpuValidation::process()
        );
        // Where Vulkan can't render (GitHub's Windows runners have a loader but no driver, and render on D3D12), its layer isn't needed; there the runner's elevation hides it too, since the loader ignores VK_ADD_LAYER_PATH in an elevated process.
        #[cfg(any(target_os = "linux", windows))]
        if let Ok(loader) = loaded_for_good(VULKAN_LOADER)
            && vulkan_device_count(loader) > 0
        {
            assert_vulkan_layer(loader);
        }
        #[cfg(windows)]
        {
            loaded_for_good("d3d12SDKLayers.dll").expect(
                "D3D12's debug layer (d3d12SDKLayers.dll, Windows' Graphics Tools) isn't loadable",
            );
        }
        // Metal's validation is the OS's, switched by its variable alone.
        #[cfg(any(target_os = "macos", target_os = "ios"))]
        assert_eq!(
            std::env::var("MTL_DEBUG_LAYER").as_deref(),
            Ok("1"),
            "MTL_DEBUG_LAYER isn't reaching this process"
        );
    }

    #[cfg(target_os = "linux")]
    const VULKAN_LOADER: &str = "libvulkan.so.1";
    #[cfg(windows)]
    const VULKAN_LOADER: &str = "vulkan-1.dll";

    /// `name`, loaded and never unloaded: the Vulkan loader, and the layers enumerating pulls in, are the same libraries wgpu's instances use in tests on other threads, and unloading them from under those can crash the process (the suspected cause of one SIGSEGV in the rll suite on ilmarinen, which didn't recur).
    #[cfg(any(target_os = "linux", windows))]
    fn loaded_for_good(name: &str) -> Result<&'static libloading::Library, libloading::Error> {
        Ok(Box::leak(Box::new(unsafe {
            libloading::Library::new(name)
        }?)))
    }

    /// How many devices the Vulkan loader finds, through a bare instance of its own.
    #[cfg(any(target_os = "linux", windows))]
    fn vulkan_device_count(library: &libloading::Library) -> u32 {
        #[repr(C)]
        struct VkInstanceCreateInfo {
            s_type: u32,
            p_next: *const std::ffi::c_void,
            flags: u32,
            p_application_info: *const std::ffi::c_void,
            enabled_layer_count: u32,
            pp_enabled_layer_names: *const *const std::ffi::c_char,
            enabled_extension_count: u32,
            pp_enabled_extension_names: *const *const std::ffi::c_char,
        }
        type Instance = *mut std::ffi::c_void;
        type Create = unsafe extern "system" fn(
            *const VkInstanceCreateInfo,
            *const std::ffi::c_void,
            *mut Instance,
        ) -> i32;
        type Enumerate =
            unsafe extern "system" fn(Instance, *mut u32, *mut *mut std::ffi::c_void) -> i32;
        type Destroy = unsafe extern "system" fn(Instance, *const std::ffi::c_void);
        let (create, enumerate, destroy) = unsafe {
            (
                library
                    .get::<Create>(b"vkCreateInstance\0")
                    .expect("the Vulkan loader has no vkCreateInstance"),
                library
                    .get::<Enumerate>(b"vkEnumeratePhysicalDevices\0")
                    .expect("the Vulkan loader has no vkEnumeratePhysicalDevices"),
                library
                    .get::<Destroy>(b"vkDestroyInstance\0")
                    .expect("the Vulkan loader has no vkDestroyInstance"),
            )
        };
        // VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO.
        let info = VkInstanceCreateInfo {
            s_type: 1,
            p_next: std::ptr::null(),
            flags: 0,
            p_application_info: std::ptr::null(),
            enabled_layer_count: 0,
            pp_enabled_layer_names: std::ptr::null(),
            enabled_extension_count: 0,
            pp_enabled_extension_names: std::ptr::null(),
        };
        let mut instance: Instance = std::ptr::null_mut();
        // VK_ERROR_INCOMPATIBLE_DRIVER and the like: no driver, so no device.
        if unsafe { create(&info, std::ptr::null(), &mut instance) } != 0 {
            return 0;
        }
        let mut count = 0;
        let enumerated = unsafe { enumerate(instance, &mut count, std::ptr::null_mut()) };
        unsafe { destroy(instance, std::ptr::null()) };
        assert_eq!(enumerated, 0, "counting the Vulkan devices failed");
        count
    }

    #[cfg(any(target_os = "linux", windows))]
    fn assert_vulkan_layer(library: &libloading::Library) {
        #[repr(C)]
        struct VkLayerProperties {
            layer_name: [std::ffi::c_char; 256],
            spec_version: u32,
            implementation_version: u32,
            description: [std::ffi::c_char; 256],
        }
        type Enumerate = unsafe extern "system" fn(*mut u32, *mut VkLayerProperties) -> i32;
        let enumerate: libloading::Symbol<Enumerate> =
            unsafe { library.get(b"vkEnumerateInstanceLayerProperties\0") }
                .expect("the Vulkan loader has no vkEnumerateInstanceLayerProperties");
        let mut count = 0;
        assert_eq!(
            unsafe { enumerate(&mut count, std::ptr::null_mut()) },
            0,
            "counting the Vulkan layers failed"
        );
        let mut layers = Vec::with_capacity(count as usize);
        assert_eq!(
            unsafe { enumerate(&mut count, layers.as_mut_ptr()) },
            0,
            "listing the Vulkan layers failed"
        );
        unsafe { layers.set_len(count as usize) };
        let names: Vec<String> = layers
            .iter()
            .map(|layer| {
                unsafe { std::ffi::CStr::from_ptr(layer.layer_name.as_ptr()) }
                    .to_string_lossy()
                    .into_owned()
            })
            .collect();
        assert!(
            names
                .iter()
                .any(|name| name == "VK_LAYER_KHRONOS_validation"),
            "the Vulkan loader finds no VK_LAYER_KHRONOS_validation, only {names:?}; is VK_ADD_LAYER_PATH reaching this process?"
        );
    }
}
