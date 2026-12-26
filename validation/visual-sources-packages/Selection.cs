using HaishinKit.Mixer.Screens;
#if TEST_Pag || TEST_Both
using HaishinKit.Mixer.Screens.Pag;
#endif
#if TEST_Lottie || TEST_Both
using HaishinKit.Mixer.Screens.Lottie;
#endif

var core = typeof(ScreenObject).Assembly;
if (core.DefinedTypes.Any(type => type.Namespace is "HaishinKit.Mixer.Screens.Pag" or "HaishinKit.Mixer.Screens.Lottie" ||
    type.Name is "PagScreenObject" or "LottieScreenObject" or "LottieScreenObjectExtensions"))
    throw new IOException("An optional animation implementation leaked into the core SDK.");

#if TEST_Pag || TEST_Both
// Header validation must work without installing libpag.
try { using var invalid = PagFrameSource.Open([0], 12, 4096, 128); throw new IOException("Invalid PAG accepted"); }
catch (InvalidDataException) { }
if (args.Length > 0)
{
    using var pag = PagScreenObject.Load(Path.Combine(args[0], "SampleAlpha.pag"), 30);
    if (pag.GetFrame(0) == null) throw new IOException("No PAG frame.");
    Console.WriteLine("PASS: standalone PAG decoding");
}
#endif

#if TEST_Lottie || TEST_Both
var asset = LottieAsset.Parse("""
    {"v":"5.7.4","w":16,"h":16,"ip":0,"op":30,"fr":30,"layers":[
    {"ty":1,"ind":1,"sw":16,"sh":16,"sc":"#ff0000","ip":0,"op":30,"st":0,
    "ks":{"o":{"a":0,"k":100},"r":{"a":0,"k":0},"p":{"a":0,"k":[0,0,0]},"a":{"a":0,"k":[0,0,0]},"s":{"a":0,"k":[100,100,100]}}}]}
    """);
await using var source = LottieScreenObject.Open(asset);
for (int i = 0; i < 250 && source.Latest == null && !source.Completion.IsCompleted; i++)
    await Task.Delay(20);
if (source.Latest is not { Width: 16, Height: 16 }) throw new IOException(source.Status);
Console.WriteLine("PASS: standalone Lottie playback");
#endif
