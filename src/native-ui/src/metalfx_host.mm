#import <Foundation/Foundation.h>
#import <Metal/Metal.h>
#import <MetalFX/MetalFX.h>

#include "cs2_metalfx.h"

#include <string>

namespace {

struct SpatialScaler {
    id<MTLFXSpatialScaler> scaler;
};

const char *EmptyReason = "";

} // namespace

extern "C" Cs2MetalFxInfo cs2_metalfx_probe(void) {
    @autoreleasepool {
        static std::string deviceName;
        static std::string reason;
        id<MTLDevice> device = MTLCreateSystemDefaultDevice();
        Cs2MetalFxInfo info{};
        info.metal_available = device != nil;
        info.max_texture_width = 0;
        info.max_texture_height = 0;
        deviceName = device ? std::string(device.name.UTF8String ?: "Metal device") : "";
        info.device_name = deviceName.c_str();

        if (device == nil) {
            reason = "MTLCreateSystemDefaultDevice returned nil";
            info.reason = reason.c_str();
            return info;
        }

        info.metalfx_available = NSClassFromString(@"MTLFXSpatialScalerDescriptor") != nil;
        info.spatial_scaler_available = info.metalfx_available;
        info.temporal_scaler_available = NSClassFromString(@"MTLFXTemporalScalerDescriptor") != nil;
        reason = info.metalfx_available ? "" : "MetalFX framework unavailable";
        info.reason = reason.empty() ? EmptyReason : reason.c_str();
        return info;
    }
}

extern "C" void *cs2_metalfx_create_spatial_scaler(uint32_t input_width,
                                                   uint32_t input_height,
                                                   uint32_t output_width,
                                                   uint32_t output_height) {
    @autoreleasepool {
        id<MTLDevice> device = MTLCreateSystemDefaultDevice();
        if (device == nil || NSClassFromString(@"MTLFXSpatialScalerDescriptor") == nil) {
            return nullptr;
        }

        MTLFXSpatialScalerDescriptor *descriptor = [MTLFXSpatialScalerDescriptor new];
        descriptor.inputWidth = input_width;
        descriptor.inputHeight = input_height;
        descriptor.outputWidth = output_width;
        descriptor.outputHeight = output_height;
        descriptor.colorTextureFormat = MTLPixelFormatRGBA16Float;
        descriptor.outputTextureFormat = MTLPixelFormatRGBA16Float;
        id<MTLFXSpatialScaler> scaler = [descriptor newSpatialScalerWithDevice:device];
        if (scaler == nil) {
            return nullptr;
        }
        auto *holder = new SpatialScaler();
        holder->scaler = scaler;
        return holder;
    }
}

extern "C" void cs2_metalfx_destroy_scaler(void *value) {
    delete static_cast<SpatialScaler *>(value);
}

extern "C" bool cs2_metalfx_encode_spatial(void *value,
                                            void *command_buffer,
                                            void *input_texture,
                                            void *output_texture,
                                            uint32_t input_width,
                                            uint32_t input_height) {
    @autoreleasepool {
        auto *holder = static_cast<SpatialScaler *>(value);
        if (holder == nullptr || holder->scaler == nil || command_buffer == nullptr ||
            input_texture == nullptr || output_texture == nullptr) {
            return false;
        }

        holder->scaler.colorTexture = (__bridge id<MTLTexture>)input_texture;
        holder->scaler.outputTexture = (__bridge id<MTLTexture>)output_texture;
        holder->scaler.inputContentWidth = input_width;
        holder->scaler.inputContentHeight = input_height;
        [holder->scaler encodeToCommandBuffer:(__bridge id<MTLCommandBuffer>)command_buffer];
        return true;
    }
}
