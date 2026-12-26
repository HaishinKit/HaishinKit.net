#include <stdio.h>
#include <stdlib.h>

// A separate, unreferenced image makes every load and unload observable.
static void record(char event) {
    const char *path = getenv("HK_BRIDGE_TRACE");
    if (!path) return;
    FILE *trace = fopen(path, "a");
    if (!trace) return;
    fputc(event, trace);
    fclose(trace);
}

__attribute__((constructor)) static void loaded(void) { record('+'); }
__attribute__((destructor)) static void unloaded(void) { record('-'); }

void hk_probe_create(void) {}
void hk_probe_destroy(void) {}
