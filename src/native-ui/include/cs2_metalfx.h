#pragma once

#include <stdbool.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

typedef struct Cs2MetalFxInfo {
    bool metal_available;
    bool metalfx_available;
    bool spatial_scaler_available;
    bool temporal_scaler_available;
    uint32_t max_texture_width;
    uint32_t max_texture_height;
    const char *device_name;
    const char *reason;
} Cs2MetalFxInfo;

Cs2MetalFxInfo cs2_metalfx_probe(void);
void *cs2_metalfx_create_spatial_scaler(uint32_t input_width,
                                        uint32_t input_height,
                                        uint32_t output_width,
                                        uint32_t output_height);
void cs2_metalfx_destroy_scaler(void *scaler);
bool cs2_metalfx_encode_spatial(void *scaler,
                                void *command_buffer,
                                void *input_texture,
                                void *output_texture,
                                uint32_t input_width,
                                uint32_t input_height);

#ifdef __cplusplus
}
#endif
