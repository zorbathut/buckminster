import Metal
import Foundation
var vm: Int32 = 0; var size = MemoryLayout<Int32>.size
sysctlbyname("kern.hv_vmm_present", &vm, &size, nil, 0)
print("kern.hv_vmm_present", vm)
for d in MTLCopyAllDevices() {
  print("device", d.name, "lowPower", d.isLowPower, "headless", d.isHeadless, "removable", d.isRemovable, "unified", d.hasUnifiedMemory, "maxBuffer", d.maxBufferLength, "argBuffersTier", d.argumentBuffersSupport.rawValue, "recommendedMaxWorkingSet", d.recommendedMaxWorkingSetSize)
  let fams: [(String, MTLGPUFamily)] = [("apple1",.apple1),("apple2",.apple2),("apple3",.apple3),("apple4",.apple4),("apple5",.apple5),("apple6",.apple6),("apple7",.apple7),("apple8",.apple8),("apple9",.apple9),("mac2",.mac2),("common3",.common3),("metal3",.metal3)]
  print("families", fams.filter { d.supportsFamily($0.1) }.map { $0.0 })
  print("bc", d.supportsBCTextureCompression, "depth24s8", d.isDepth24Stencil8PixelFormatSupported, "raytracing", d.supportsRaytracing, "float32filter", d.supports32BitFloatFiltering)
}
