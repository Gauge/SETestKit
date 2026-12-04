using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace SETestKit.Search;

internal sealed class References(Image image, IReadOnlySet<string> types, IReadOnlyDictionary<string, HashSet<string>> members)
{
    private static readonly Dictionary<ushort, OperandType> Operands = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(field => (OpCode)field.GetValue(null)!)
        .ToDictionary(op => unchecked((ushort)op.Value), op => op.OperandType);

    private readonly Dictionary<EntityHandle, bool> tokens = new();
    private readonly Signatures signatures = new(image, types);
    private MetadataReader Reader => image.Reader;
    private bool TypeOnly => members.Count == 0;

    internal void Find(HashSet<Symbol> results)
    {
        foreach (var handle in Reader.TypeDefinitions)
        {
            var type = Reader.GetTypeDefinition(handle);
            string name = image.Name(handle);
            if (name == "<Module>")
                continue;
            if (TypeOnly && (Mentions(type.BaseType) || Attributes(type.GetCustomAttributes()) ||
                GenericParameters(type.GetGenericParameters()) ||
                type.GetInterfaceImplementations().Any(h =>
                {
                    var implemented = Reader.GetInterfaceImplementation(h);
                    return Mentions(implemented.Interface) || Attributes(implemented.GetCustomAttributes());
                })))
                results.Add(new Symbol("type", name));

            foreach (var method in type.GetMethods())
                if (Method(Reader.GetMethodDefinition(method)))
                    results.Add(new Symbol("method", name, Reader.GetString(Reader.GetMethodDefinition(method).Name)));
            foreach (var h in type.GetMethodImplementations())
            {
                var implementation = Reader.GetMethodImplementation(h);
                if (Mentions(implementation.MethodDeclaration) && implementation.MethodBody.Kind == HandleKind.MethodDefinition)
                    results.Add(new Symbol("method", name, Reader.GetString(
                        Reader.GetMethodDefinition((MethodDefinitionHandle)implementation.MethodBody).Name)));
            }

            if (TypeOnly)
                Declarations(type, name, results);
        }
    }

    private void Declarations(TypeDefinition type, string name, HashSet<Symbol> results)
    {
        foreach (var h in type.GetFields())
        {
            var field = Reader.GetFieldDefinition(h);
            if (Attributes(field.GetCustomAttributes()) || field.DecodeSignature(signatures, null).Found)
                results.Add(new Symbol("field", name, Reader.GetString(field.Name)));
        }
        foreach (var h in type.GetProperties())
        {
            var property = Reader.GetPropertyDefinition(h);
            if (Attributes(property.GetCustomAttributes()) || Signatures.Any(property.DecodeSignature(signatures, null)))
                results.Add(new Symbol("property", name, Reader.GetString(property.Name)));
        }
        foreach (var h in type.GetEvents())
        {
            var evt = Reader.GetEventDefinition(h);
            if (Attributes(evt.GetCustomAttributes()) || Mentions(evt.Type))
                results.Add(new Symbol("event", name, Reader.GetString(evt.Name)));
        }
    }

    private bool Method(MethodDefinition method)
    {
        if (TypeOnly && (Signatures.Any(method.DecodeSignature(signatures, null)) ||
            Attributes(method.GetCustomAttributes()) || GenericParameters(method.GetGenericParameters()) ||
            method.GetParameters().Any(h => Attributes(Reader.GetParameter(h).GetCustomAttributes()))))
            return true;
        if (method.RelativeVirtualAddress == 0 ||
            (method.ImplAttributes & (MethodImplAttributes.CodeTypeMask | MethodImplAttributes.ManagedMask)) != MethodImplAttributes.IL)
            return false;
        var body = image.Body(method.RelativeVirtualAddress);
        if (TypeOnly && ((!body.LocalSignature.IsNil &&
            Signatures.Any(Reader.GetStandaloneSignature(body.LocalSignature).DecodeLocalSignature(signatures, null))) ||
            body.ExceptionRegions.Any(region => region.Kind == ExceptionRegionKind.Catch && Mentions(region.CatchType))))
            return true;
        return Instructions(body.GetILReader());
    }

    private bool Attributes(CustomAttributeHandleCollection attributes) =>
        attributes.Any(h => Mentions(Reader.GetCustomAttribute(h).Constructor));

    private bool GenericParameters(GenericParameterHandleCollection parameters) => parameters.Any(h =>
    {
        var parameter = Reader.GetGenericParameter(h);
        return Attributes(parameter.GetCustomAttributes()) || parameter.GetConstraints().Any(c =>
        {
            var constraint = Reader.GetGenericParameterConstraint(c);
            return Mentions(constraint.Type) || Attributes(constraint.GetCustomAttributes());
        });
    });

    private bool Instructions(BlobReader il)
    {
        while (il.RemainingBytes != 0)
        {
            ushort opcode = il.ReadByte();
            if (opcode == 0xfe)
                opcode = (ushort)(0xfe00 | il.ReadByte());
            if (!Operands.TryGetValue(opcode, out var operand))
                throw new BadImageFormatException($"unknown IL opcode {opcode:x4}");
            switch (operand)
            {
                case OperandType.InlineMethod:
                case OperandType.InlineField:
                case OperandType.InlineType:
                case OperandType.InlineTok:
                case OperandType.InlineSig:
                    if (Mentions(MetadataTokens.EntityHandle(il.ReadInt32())))
                        return true;
                    break;
                case OperandType.InlineSwitch:
                    int count = il.ReadInt32();
                    il.Offset += checked(4 * count);
                    break;
                default:
                    il.Offset += operand switch
                    {
                        OperandType.InlineNone => 0,
                        OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                        OperandType.InlineVar => 2,
                        OperandType.InlineBrTarget or OperandType.InlineI or OperandType.InlineString or OperandType.ShortInlineR => 4,
                        OperandType.InlineI8 or OperandType.InlineR => 8,
                        _ => throw new BadImageFormatException($"unexpected IL operand {operand}")
                    };
                    break;
            }
        }
        return false;
    }

    private bool Mentions(EntityHandle handle)
    {
        if (handle.IsNil)
            return false;
        if (!tokens.TryGetValue(handle, out bool found))
        {
            found = Match(handle);
            tokens.Add(handle, found);
        }
        return found;
    }

    private bool Match(EntityHandle handle)
    {
        switch (handle.Kind)
        {
            case HandleKind.TypeDefinition:
            case HandleKind.TypeReference:
                return TypeOnly && types.Contains(image.Name(handle));
            case HandleKind.TypeSpecification:
                return TypeOnly && signatures.Specification((TypeSpecificationHandle)handle).Found;
            case HandleKind.MemberReference:
                var member = Reader.GetMemberReference((MemberReferenceHandle)handle);
                if (!TypeOnly)
                    return Member(member.Parent, member.Name);
                return Mentions(member.Parent) || (member.GetKind() == MemberReferenceKind.Field
                    ? member.DecodeFieldSignature(signatures, null).Found
                    : Signatures.Any(member.DecodeMethodSignature(signatures, null)));
            case HandleKind.MethodDefinition:
                var method = Reader.GetMethodDefinition((MethodDefinitionHandle)handle);
                return TypeOnly
                    ? Mentions(method.GetDeclaringType()) || Signatures.Any(method.DecodeSignature(signatures, null))
                    : Member(method.GetDeclaringType(), method.Name);
            case HandleKind.FieldDefinition:
                var field = Reader.GetFieldDefinition((FieldDefinitionHandle)handle);
                return TypeOnly
                    ? Mentions(field.GetDeclaringType()) || field.DecodeSignature(signatures, null).Found
                    : Member(field.GetDeclaringType(), field.Name);
            case HandleKind.MethodSpecification:
                var generic = Reader.GetMethodSpecification((MethodSpecificationHandle)handle);
                return Mentions(generic.Method) || (TypeOnly && Signatures.Any(generic.DecodeSignature(signatures, null)));
            case HandleKind.StandaloneSignature:
                return TypeOnly && Signatures.Any(Reader.GetStandaloneSignature((StandaloneSignatureHandle)handle)
                    .DecodeMethodSignature(signatures, null));
            default:
                return false;
        }
    }

    private bool Member(EntityHandle owner, StringHandle name) =>
        members.TryGetValue(image.Name(owner), out var names) && names.Contains(Reader.GetString(name));
}
