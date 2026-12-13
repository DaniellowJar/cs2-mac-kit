#pragma once

#ifdef __cplusplus
extern "C" {
#endif

// Called by the WebKit host when the page fires an engine event
// (e.g. "app.ready.subscribe"). `args_json` is a JSON array or NULL.
// Returns the number of managed callbacks that were invoked.
int cs2_cohtml_dispatch_event(const char *name, const char *args_json);

// True once a view has been created and its page has signalled readiness.
int cs2_cohtml_has_view(void);

#ifdef __cplusplus
}
#endif
