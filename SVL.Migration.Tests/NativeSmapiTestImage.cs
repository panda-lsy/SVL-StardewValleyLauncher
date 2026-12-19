using System.Buffers.Binary;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;

namespace SVL.Android;

internal static class NativeSmapiTestImage
{
    internal static void AdaptMachine(byte[] image)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64) return;
        using var reader = new PEReader(new MemoryStream(image, writable: false));
        var headers = reader.PEHeaders;
        if (headers.CoffHeader.Machine != Machine.Arm64 ||
            headers.PEHeader?.Magic != PEMagic.PE32Plus ||
            headers.PEHeader.AddressOfEntryPoint != 0 ||
            headers.CorHeader?.Flags != CorFlags.ILOnly ||
            headers.CorHeader.ManagedNativeHeaderDirectory.Size != 0)
            throw new InvalidDataException("Expected an IL-only ARM64 Android test image.");
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(headers.CoffHeaderStartOffset), (ushort)Machine.Amd64);
    }
}
