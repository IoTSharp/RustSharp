using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace RustSharp.CodeGen.IL;

public static partial class ClrLirEmitter
{
    private static void EmitUtf8OutputInitialization(MetadataBuilder metadata, InstructionEncoder encoder)
    {
        BlobHandle token = metadata.GetOrAddBlob((ImmutableArray<byte>)[0xb0, 0x3f, 0x5f, 0x7f, 0x11, 0xd5, 0x0a, 0x3a]);
        AssemblyReferenceHandle runtime = Assembly("System.Runtime");
        TypeReferenceHandle console = Type(Assembly("System.Console"), "System", "Console");
        TypeReferenceHandle stream = Type(runtime, "System.IO", "Stream");
        TypeReferenceHandle writer = Type(runtime, "System.IO", "StreamWriter");
        TypeReferenceHandle textWriter = Type(runtime, "System.IO", "TextWriter");
        TypeReferenceHandle encoding = Type(runtime, "System.Text", "Encoding");
        TypeReferenceHandle utf8 = Type(Assembly("System.Text.Encoding.Extensions"), "System.Text", "UTF8Encoding");

        encoder.Call(Member(console, "OpenStandardOutput", false, 0,
            result => result.Type().Type(stream, false), static _ => { }));
        encoder.LoadConstantI4(0);
        encoder.OpCode(ILOpCode.Newobj);
        encoder.Token(Member(utf8, ".ctor", true, 1, static result => result.Void(),
            static parameters => parameters.AddParameter().Type().Boolean()));
        encoder.LoadConstantI4(1024);
        encoder.LoadConstantI4(1);
        encoder.OpCode(ILOpCode.Newobj);
        encoder.Token(Member(writer, ".ctor", true, 4, static result => result.Void(), parameters =>
        {
            parameters.AddParameter().Type().Type(stream, false);
            parameters.AddParameter().Type().Type(encoding, false);
            parameters.AddParameter().Type().Int32();
            parameters.AddParameter().Type().Boolean();
        }));
        encoder.OpCode(ILOpCode.Dup);
        encoder.LoadConstantI4(1);
        encoder.OpCode(ILOpCode.Callvirt);
        encoder.Token(Member(writer, "set_AutoFlush", true, 1, static result => result.Void(),
            static parameters => parameters.AddParameter().Type().Boolean()));
        encoder.OpCode(ILOpCode.Dup);
        encoder.LoadString(metadata.GetOrAddUserString("\n"));
        encoder.OpCode(ILOpCode.Callvirt);
        encoder.Token(Member(textWriter, "set_NewLine", true, 1, static result => result.Void(),
            static parameters => parameters.AddParameter().Type().String()));
        encoder.Call(Member(console, "SetOut", false, 1, static result => result.Void(),
            parameters => parameters.AddParameter().Type().Type(textWriter, false)));

        AssemblyReferenceHandle Assembly(string name) => metadata.AddAssemblyReference(
            metadata.GetOrAddString(name), new Version(10, 0, 0, 0), default, token, default, default);
        TypeReferenceHandle Type(AssemblyReferenceHandle assembly, string ns, string name) =>
            metadata.AddTypeReference(assembly, metadata.GetOrAddString(ns), metadata.GetOrAddString(name));
        MemberReferenceHandle Member(TypeReferenceHandle parent, string name, bool instance, int count,
            Action<ReturnTypeEncoder> result, Action<ParametersEncoder> parameters)
        {
            var signature = new BlobBuilder();
            new BlobEncoder(signature).MethodSignature(isInstanceMethod: instance).Parameters(count, result, parameters);
            return metadata.AddMemberReference(parent, metadata.GetOrAddString(name), metadata.GetOrAddBlob(signature));
        }
    }
}
