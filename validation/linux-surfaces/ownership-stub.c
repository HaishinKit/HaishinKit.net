/* Run from validation/linux-surfaces on Linux or macOS, without a GPU.
   mkdir -p obj/ownership
   cc -shared -fPIC ownership-stub.c -o obj/ownership/full.so
   dotnet run -c Release -- --ownership-stub obj/ownership/full.so
   cc -shared -fPIC -DOMIT_UV ownership-stub.c -o obj/ownership/missing.so
   dotnet run -c Release -- --ownership-stub obj/ownership/missing.so
*/
#include <stdint.h>
#include <assert.h>

static int references;
static uint32_t uv_size;
int hk_va_select_render_node(int number) { (void)number; return 0; }
void hk_va_surface_enable_split_nv12(void) {}
int test_references(void) { return references; }
void *test_image(uint32_t size) {
    assert(references == 0);
    references = 1;
    uv_size = size;
    return &uv_size;
}
void *hk_va_surface_retain(void *image) {
    assert(image == &uv_size && references > 0);
    ++references;
    return image;
}
void hk_va_surface_release(void *image) {
    assert(image == &uv_size && references > 0);
    --references;
}
#ifndef OMIT_UV
uint32_t hk_va_surface_uv_object(void *image, uint64_t *modifier) {
    assert(image == &uv_size && references > 0);
    *modifier = 7;
    return uv_size;
}
#endif
