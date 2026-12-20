# NV12 composition shader

`hlg-compose.comp` uses the same storage-buffer bindings with the second integer of the last layer vector carrying the input format. Values 0 through 3 select BT.601 NV12, BT.709 NV12, BT.2020 HLG P010 and sRGB encoded as BT.601 NV12. Input samples are limited range. P010 samples use the high ten bits of each little-endian 16-bit word. The HLG shader consumes the first 16 bytes of the existing push constants and dispatches one invocation per pair of luma samples. Chroma is averaged over the four composited pixels sharing a 4:2:0 sample. Compile with `glslang -V --target-env vulkan1.0 -Os -o hlg-compose.spv hlg-compose.comp`.

`nv12-compose.comp` is the shared GLSL source. The C# project embeds the checked-in SPIR-V built for Vulkan 1.0. The shader uses compute and storage buffers, with no platform extensions. Android can compile the same source with the NDK's shader compiler.

From this directory:

~~~sh
glslang -V --target-env vulkan1.0 -Os -o nv12-compose.spv nv12-compose.comp
glslc --target-env=vulkan1.0 -O -o nv12-compose.spv nv12-compose.comp
~~~

The checked-in modules use `glslc --target-env=vulkan1.0 -O`. Recompile both modules when `rounded-corners.glsl` changes. Each command produces a module with entry point `main`. Use one compiler per build.

## Vulkan binding contract

All integers are little-endian. Use storage-buffer descriptors in set 0.

| Binding | Access | Contents |
| --- | --- | --- |
| 0 | Read | Concatenated tightly packed NV12 inputs (Y then interleaved UV), with an optional full-resolution 8-bit alpha plane for each layer. Round allocated buffer size up to four bytes. |
| 1 | Read | One 48-byte `std430` record per visible layer in back-to-front order. Twelve signed 32-bit integers in this order: source byte offset, source width, source height, opacity (0–255), destination X, Y, width, height; alpha-plane byte offset (-1 means opaque); format (zero for NV12 composition), effective corner radius (IEEE 754 float bits), packed aspect-fill clip size (width in low 16 bits, height in high 16 bits, zero for the drawn rectangle). |
| 2 | Write | Tightly packed NV12 output. Bind at least the output byte count rounded up to four bytes. |

Supply 24 bytes of push constants. The first five fields are unsigned 32-bit integers in order: canvas width, canvas height, output byte count, layer count, and effect (0 none, 1 monochrome, 2 sepia, 3 mosaic). The last field is a 32-bit float giving the mosaic grid scale (normally 64). Widths, heights and destination coordinates must be even. For host readback the output byte count is `width * height * 3 / 2`. For DXGI it is `((width + 3) & ~3) * height * 3 / 2`. The shader pads only the end of each shared row and samples using the visible width. Use coherent mapped memory or explicit flush/invalidate as appropriate, and synchronize storage writes before reading the output. Dispatch `ceil(outputByteCount / 512)` workgroups along X (128 invocations per group) and one each along Y and Z. With an empty scene, bind valid input and layer buffers of at least four bytes each.

The C# host filters fully clipped layers and bounds dimensions to 8192 before dispatch. Hosts must respect their device's storage range and dispatch limits. The CPU-output path reads back NV12 for the software encoder. The DXGI path writes to device-local storage, copies the packed NV12 bytes into a Vulkan R32_UINT image imported from a same-adapter D3D11 texture, and transfers ownership with a Win32 keyed mutex. A D3D11 compute pass unpacks those bytes into both planes of the NV12 encoder texture. Media Foundation receives that texture via MFCreateDXGISurfaceBuffer. Android camera/codec surfaces use platform-specific integration.

The monochrome and sepia coefficients and the mosaic UV quantization are adapted from HaishinKit.kt revision d236deed33f9a2c3dabe88ece440720dc9d2fd42 (scene-monochrome.frag, scene-sepia.frag, scene-mosaic.frag). This compute path uses limited-range BT.601 NV12 and nearest-neighbor sampling; it does not import the Android renderer's sampler or crop state.


`hlg-sdr.comp` converts packed BT.2020 P010 into limited-range BT.601 NV12.
Binding 1 supplies tone curves from the CPU converter. Rows are tightly packed.
For widths divisible by four each invocation emits four columns of two luma rows
and one UV row. Other widths use one invocation per output word, including
words that span two rows. Round up the final allocation to four bytes.
Rebuild with `glslc --target-env=vulkan1.0 -O -o hlg-sdr.spv hlg-sdr.comp`.

## NV12 renditions

`nv12-half.comp` reads packed BT.601 NV12 at binding 0 and writes packed
NV12 at binding 2. Its four unsigned push constants give the input width,
input height, output width and output height. Halve each input dimension and
round down to even. The shader averages four samples per channel, dropping
incomplete edges, with separate U and V averages. Round buffer allocations
up to four bytes. Dispatch one invocation per output word in groups of 128.

```sh
glslc --target-env=vulkan1.0 -O -o nv12-half.spv nv12-half.comp
```
