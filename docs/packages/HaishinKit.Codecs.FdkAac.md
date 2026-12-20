# HaishinKit.Codecs.FdkAac

AAC audio support with the Fraunhofer FDK AAC library. NuGet also installs the matching HaishinKit SDK for .NET 10.

```sh
dotnet add package HaishinKit.Codecs.FdkAac --prerelease
```

Register once at startup before creating encoders or decoders.

```csharp
using HaishinKit.Codecs;

FdkAacCodec.Register();
```

Supply FDK-AAC 2.x for Linux AAC (`libfdk-aac.so.2`), Windows AAC at
additional sample rates (`libfdk-aac-2.dll`) or macOS encoding above 48 kHz
(`libfdk-aac.2.dylib`). Check redistribution and patent terms separately.

Registration does not load or validate native libraries. Use `CodecCapabilities` to check availability on the target device. The standard package does not bundle native codecs.
