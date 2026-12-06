using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace SETestKit.Search;

internal sealed class Image : IDisposable
{
    private readonly PEReader pe;
    private readonly Dictionary<EntityHandle, string> names = new();
    private readonly Signatures signatures;
    internal MetadataReader Reader { get; }
    internal string AssemblyName { get; }

    private Image(PEReader pe)
    {
        this.pe = pe;
        Reader = pe.GetMetadataReader(MetadataReaderOptions.None);
        AssemblyName = Reader.IsAssembly ? Reader.GetString(Reader.GetAssemblyDefinition().Name) : "";
        signatures = new Signatures(this);
    }

    internal static Image? Open(string path)
    {
        var pe = new PEReader(File.OpenRead(path));
        try
        {
            if (pe.HasMetadata)
                return new Image(pe);
            pe.Dispose();
            return null;
        }
        catch (BadImageFormatException ex)
        {
            pe.Dispose();
            throw new BadImageFormatException($"{Path.GetFileName(path)}: {ex.Message}", ex);
        }
    }

    internal string Name(EntityHandle handle)
    {
        if (handle.IsNil)
            return "";
        if (names.TryGetValue(handle, out string? name))
            return name;
        switch (handle.Kind)
        {
            case HandleKind.TypeDefinition:
                var type = Reader.GetTypeDefinition((TypeDefinitionHandle)handle);
                var outer = type.GetDeclaringType();
                name = outer.IsNil ? Qualified(type.Namespace, type.Name) : Name(outer) + "+" + Reader.GetString(type.Name);
                break;
            case HandleKind.TypeReference:
                var reference = Reader.GetTypeReference((TypeReferenceHandle)handle);
                name = reference.ResolutionScope.Kind == HandleKind.TypeReference
                    ? Name(reference.ResolutionScope) + "+" + Reader.GetString(reference.Name)
                    : Qualified(reference.Namespace, reference.Name);
                break;
            case HandleKind.TypeSpecification:
                name = signatures.Specification((TypeSpecificationHandle)handle).Name ?? "";
                break;
            default:
                return "";
        }
        names.Add(handle, name);
        return name;
    }

    private string Qualified(StringHandle space, StringHandle name) =>
        space.IsNil ? Reader.GetString(name) : Reader.GetString(space) + "." + Reader.GetString(name);

    internal MethodBodyBlock Body(int offset) => pe.GetMethodBody(offset);
    public void Dispose() => pe.Dispose();
}

internal readonly record struct TypeUse(string? Name, bool Found)
{
    internal TypeUse With(TypeUse other) => new(Name, Found || other.Found);
}

// Decodes signatures without loading any game types. A generic instance keeps its open
// type name for inheritance and member ownership, and can also reference any type argument.
internal sealed class Signatures(Image image, IReadOnlySet<string>? targets = null) : ISignatureTypeProvider<TypeUse, object?>
{
    private readonly Dictionary<TypeSpecificationHandle, TypeUse> specifications = new();

    internal TypeUse Specification(TypeSpecificationHandle handle)
    {
        if (!specifications.TryGetValue(handle, out var result))
        {
            result = image.Reader.GetTypeSpecification(handle).DecodeSignature(this, null);
            specifications.Add(handle, result);
        }
        return result;
    }

    private TypeUse Named(EntityHandle handle)
    {
        string name = image.Name(handle);
        return new TypeUse(name, targets?.Contains(name) == true);
    }

    internal static bool Any(ImmutableArray<TypeUse> types)
    {
        foreach (var type in types)
            if (type.Found)
                return true;
        return false;
    }

    internal static bool Any(MethodSignature<TypeUse> signature) =>
        signature.ReturnType.Found || Any(signature.ParameterTypes);

    public TypeUse GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) => Named(handle);
    public TypeUse GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) => Named(handle);
    public TypeUse GetTypeFromSpecification(MetadataReader reader, object? context, TypeSpecificationHandle handle, byte rawTypeKind) =>
        Specification(handle);
    public TypeUse GetGenericInstantiation(TypeUse type, ImmutableArray<TypeUse> args) => new(type.Name, type.Found || Any(args));
    public TypeUse GetFunctionPointerType(MethodSignature<TypeUse> signature) => new(null, Any(signature));
    public TypeUse GetModifiedType(TypeUse modifier, TypeUse type, bool isRequired) => type.With(modifier);
    public TypeUse GetArrayType(TypeUse element, ArrayShape shape) => element;
    public TypeUse GetSZArrayType(TypeUse element) => element;
    public TypeUse GetByReferenceType(TypeUse element) => element;
    public TypeUse GetPointerType(TypeUse element) => element;
    public TypeUse GetPinnedType(TypeUse element) => element;
    public TypeUse GetPrimitiveType(PrimitiveTypeCode code) => default;
    public TypeUse GetGenericMethodParameter(object? context, int index) => default;
    public TypeUse GetGenericTypeParameter(object? context, int index) => default;
}
