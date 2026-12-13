#pragma once

#include <stdbool.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

bool cs2_webkit_host_start(const char *ui_root);
void cs2_webkit_host_stop(void);
bool cs2_webkit_host_resize(uint32_t width, uint32_t height);
bool cs2_webkit_host_emit_event(const char *name, const char *payload_json);
bool cs2_webkit_host_eval(const char *javascript);

#ifdef __cplusplus
}
#endif
