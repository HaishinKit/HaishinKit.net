import 'dart:ffi';

void main(List<String> args) {
  final library = DynamicLibrary.open(args.single);
  final render = library
      .lookupFunction<IntPtr Function(Int32), int Function(int)>(
        'preview_render',
      );
  final check = library
      .lookupFunction<Uint32 Function(IntPtr), int Function(int)>(
        'preview_check',
      );
  final close = library.lookupFunction<Void Function(), void Function()>(
    'preview_close',
  );
  for (var run = 0; run < 2; run++) {
    try {
      int? previous;
      for (final mode in [0, 1, 2, 0]) {
        final handle = render(mode);
        if (handle == 0 || (previous != null && handle != previous)) {
          throw StateError('Expected a reusable shared DXGI handle');
        }
        previous = handle;
        final pixel = check(handle);
        final r = (pixel >> 16) & 255;
        final g = (pixel >> 8) & 255;
        final b = pixel & 255;
        final valid = switch (mode) {
          0 => r >= 250 && g <= 3 && b <= 3,
          1 => r <= 3 && g <= 3 && b <= 3,
          _ => r >= 245 && g >= 245 && b >= 245,
        };
        if (pixel >> 24 != 255 || !valid) {
          throw StateError(
            'Unexpected BGRA output for mode $mode: ${pixel.toRadixString(16)}',
          );
        }
        print('PASS DXGI mode=$mode pixel=${pixel.toRadixString(16)}');
      }
    } finally {
      close();
    }
  }
}
