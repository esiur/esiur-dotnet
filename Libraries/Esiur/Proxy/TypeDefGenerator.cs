using Esiur.Data;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Linq;
using System.Text.RegularExpressions;
using Esiur.Resource;
using System.Diagnostics;
using Esiur.Data.Types;
using Esiur.Protocol;

namespace Esiur.Proxy;

public static class TypeDefGenerator
{
    private const string GeneratedFilesManifestName = ".esiur-generated-files";
    internal static Regex urlRegex = new Regex(@"^(?:([\S]*)://([^/]*)/?)");

    //public static string ToLiteral(string valueTextForCompiler)
    //{
    //    return SymbolDisplay.FormatLiteral(valueTextForCompiler, false);
    //}

    static string ToLiteral(string input)
    {
        if (input == null) return "null";

        var literal = new StringBuilder();
        literal.Append("\"");
        foreach (var c in input)
        {
            switch (c)
            {
                case '\"': literal.Append("\\\""); break;
                case '\\': literal.Append(@"\\"); break;
                case '\0': literal.Append(@"\0"); break;
                case '\a': literal.Append(@"\a"); break;
                case '\b': literal.Append(@"\b"); break;
                case '\f': literal.Append(@"\f"); break;
                case '\n': literal.Append(@"\n"); break;
                case '\r': literal.Append(@"\r"); break;
                case '\t': literal.Append(@"\t"); break;
                case '\v': literal.Append(@"\v"); break;
                default:
                    // ASCII printable character
                    if (c >= 0x20 && c <= 0x7e)
                    {
                        literal.Append(c);
                        // As UTF16 escaped character
                    }
                    else
                    {
                        literal.Append(@"\u");
                        literal.Append(((int)c).ToString("x4"));
                    }
                    break;
            }
        }
        literal.Append("\"");
        return literal.ToString();
    }


    static readonly Regex identifierRegex = new Regex(@"^[\p{L}_][\p{L}\p{Nd}_]*$", RegexOptions.CultureInvariant);

    static readonly HashSet<string> reservedWords = new HashSet<string>(StringComparer.Ordinal)
    {
        "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked", "class",
        "const", "continue", "decimal", "default", "delegate", "do", "double", "else", "enum", "event",
        "explicit", "extern", "false", "finally", "fixed", "float", "for", "foreach", "goto", "if",
        "implicit", "in", "int", "interface", "internal", "is", "lock", "long", "namespace", "new", "null",
        "object", "operator", "out", "override", "params", "private", "protected", "public", "readonly",
        "ref", "return", "sbyte", "sealed", "short", "sizeof", "stackalloc", "static", "string", "struct",
        "switch", "this", "throw", "true", "try", "typeof", "uint", "ulong", "unchecked", "unsafe",
        "ushort", "using", "virtual", "void", "volatile", "while",
    };

    /// <summary>
    /// Whether a name a remote node sent can be written into generated source as an identifier.
    /// Anything else is refused: written as it is, it would be code of that node's choosing in
    /// the project that compiles the proxy.
    /// </summary>
    internal static bool IsIdentifier(string name)
        => !string.IsNullOrEmpty(name) && identifierRegex.IsMatch(name) && !reservedWords.Contains(name);

    static void EnsureIdentifier(string name, string what, string owner)
    {
        if (!IsIdentifier(name))
            throw new InvalidDataException(
                $"The {what} {ToLiteral(name)} of remote type {ToLiteral(owner)} is not a valid identifier; no code is generated for it.");
    }

    static void EnsureTypeName(string name)
    {
        if (string.IsNullOrEmpty(name) || !name.Split('.').All(IsIdentifier))
            throw new InvalidDataException(
                $"The remote type name {ToLiteral(name)} is not a valid type name; no code is generated for it.");
    }

    /// <summary>
    /// Refuses a type definition whose names cannot be written as identifiers. Every generator
    /// calls it first, for the type and for the types it may refer to.
    /// </summary>
    internal static void EnsureGeneratable(RemoteTypeDef typeDef, TypeDef[] typeDefs)
    {
        EnsureTypeName(typeDef.Name);

        if (typeDefs != null)
            foreach (var other in typeDefs)
                if (other != null)
                    EnsureTypeName(other.Name);

        foreach (var p in typeDef.Properties ?? Array.Empty<PropertyDef>())
            EnsureIdentifier(p.Name, "property name", typeDef.Name);

        foreach (var c in typeDef.Constants ?? Array.Empty<ConstantDef>())
            EnsureIdentifier(c.Name, "constant name", typeDef.Name);

        foreach (var e in typeDef.Events ?? Array.Empty<EventDef>())
            EnsureIdentifier(e.Name, "event name", typeDef.Name);

        foreach (var f in typeDef.Functions ?? Array.Empty<FunctionDef>())
        {
            EnsureIdentifier(f.Name, "function name", typeDef.Name);
            foreach (var a in f.Arguments ?? Array.Empty<ArgumentDef>())
                EnsureIdentifier(a.Name, "argument name", typeDef.Name + "." + f.Name);
        }
    }

    /// <summary>The C# literal of a constant's value; a value that has none is refused.</summary>
    internal static string ToConstantLiteral(object value, string owner, string name)
    {
        var invariant = System.Globalization.CultureInfo.InvariantCulture;

        switch (value)
        {
            case null: return "default";
            case bool b: return b ? "true" : "false";
            case string s: return ToLiteral(s);
            case char c: return "(char)" + ((int)c).ToString(invariant);
            case sbyte or byte or short or ushort or int or uint or long or ulong:
                return ((IFormattable)value).ToString(null, invariant);
            case float f when !float.IsNaN(f) && !float.IsInfinity(f):
                return f.ToString("R", invariant) + "f";
            case double d when !double.IsNaN(d) && !double.IsInfinity(d):
                return d.ToString("R", invariant) + "d";
            case decimal m: return m.ToString(invariant) + "m";
        }

        throw new InvalidDataException(
            $"The value of constant {ToLiteral(name)} of remote type {ToLiteral(owner)} has no C# literal; no code is generated for it.");
    }

    static string ToEnumMemberLiteral(object value, string owner, string name)
    {
        if (value is sbyte or byte or short or ushort or int or uint or long or ulong)
            return ((IFormattable)value).ToString(null, System.Globalization.CultureInfo.InvariantCulture);

        throw new InvalidDataException(
            $"The value of enum member {ToLiteral(name)} of remote type {ToLiteral(owner)} is not an integer; no code is generated for it.");
    }


    internal static string GenerateRecord(RemoteTypeDef typeDef, TypeDef[] typeDefs)
    {
        EnsureGeneratable(typeDef, typeDefs);

        var cls = typeDef.Name.Split('.');

        var nameSpace = string.Join(".", cls.Take(cls.Length - 1));
        var className = cls.Last();


        var rt = new StringBuilder();

        rt.AppendLine("using System;\r\nusing Esiur.Resource;\r\nusing Esiur.Core;\r\nusing Esiur.Data;\r\nusing Esiur.Protocol;");
        rt.AppendLine($"namespace {nameSpace} {{");

        if (typeDef.Annotations != null)
        {
            foreach (var ann in typeDef.Annotations)
            {
                rt.AppendLine($"[Annotation({ToLiteral(ann.Key)}, {ToLiteral(ann.Value)})]");
            }
        }

        //rt.AppendLine($"[TypeId(\"{typeDef.Id.Data.ToHex(0, 16, null)}\")]");
        rt.AppendLine($"[Remote({ToLiteral(typeDef.Name)}, {ToLiteral(typeDef.Domain ?? "")})]");
        rt.AppendLine($"[Export] public class {className} : IRecord {{");


        foreach (var p in typeDef.Properties)
        {
            var pdTypeName = GetTypeName(p.ValueType, typeDefs);


            if (p.Annotations != null)
            {
                foreach (var ann in p.Annotations)
                {
                    rt.AppendLine($"[Annotation({ToLiteral(ann.Key)}, {ToLiteral(ann.Value)})]");
                }
            }


            rt.AppendLine($"{GetTensorShapeAttribute(p.ValueType)}public {pdTypeName} {p.Name} {{ get; set; }}");
            rt.AppendLine();
        }

        rt.AppendLine("\r\n}\r\n}");

        return rt.ToString();
    }

    internal static string GenerateEnum(RemoteTypeDef typeDef, TypeDef[] typeDefs)
    {
        EnsureGeneratable(typeDef, typeDefs);

        var cls = typeDef.Name.Split('.');

        var nameSpace = string.Join(".", cls.Take(cls.Length - 1));
        var className = cls.Last();

        var rt = new StringBuilder();

        rt.AppendLine("using System;\r\nusing Esiur.Resource;\r\nusing Esiur.Core;\r\nusing Esiur.Data;\r\nusing Esiur.Protocol;");
        rt.AppendLine($"namespace {nameSpace} {{");

        if (typeDef.Annotations != null)
        {
            foreach (var ann in typeDef.Annotations)
            {
                rt.AppendLine($"[Annotation({ToLiteral(ann.Key)}, {ToLiteral(ann.Value)})]");
            }
        }

        //rt.AppendLine($"[TypeId(\"{typeDef.Id.Data.ToHex(0, 16, null)}\")]");
        rt.AppendLine($"[Remote({ToLiteral(typeDef.Name)}, {ToLiteral(typeDef.Domain ?? "")})]");

        rt.AppendLine($"[Export] public enum {className} {{");

        rt.AppendLine(String.Join(",\r\n", typeDef.Constants.Select(x => $"{x.Name}={ToEnumMemberLiteral(x.Value, typeDef.Name, x.Name)}")));

        rt.AppendLine("\r\n}\r\n}");

        return rt.ToString();
    }


    /// <summary>
    /// The C# name of a type descriptor, as the generated proxies spell it. A tensor is
    /// <c>Tensor&lt;element&gt;</c>; its declared shape is not part of the C# type and is emitted
    /// by <see cref="GetTensorShapeAttribute"/>.
    /// </summary>
    public static string GetTypeName(Tru tru, TypeDef[] typeDefs)
    {
        string name = null;

        if (tru is TruTypeDef truTypeDef)
        {
            // A well-known definition is a class of this library, not a generated one.
            name = truTypeDef.TypeDef is LocalTypeDef local && WellKnownTypeDefs.IsWellKnown(local.Id)
                ? local.DefinedType.FullName
                : truTypeDef.TypeDef.Name;// typeDefs.First(x => x.Id == tru.TypeDef.Value.Value).Name;
        }
        else if (tru is TruTensor truTensor)
        {
            name = "Tensor<" + GetTensorElementName(truTensor.ElementType) + ">";
        }
        else if (tru is TruRagged truRagged)
        {
            name = "RaggedTensor<" + GetTensorElementName(truRagged.ElementType) + ">";
        }
        //if (tru.Identifier == TruIdentifier.TypedResource)// == DataType.Resource)
        //    name = typeDefs.First(x => x.Id == tru.UUID && (x.Kind == TypeDefKind.Resource)).Name;
        //else if (tru.Identifier == TruIdentifier.TypedRecord)
        //    name = typeDefs.First(x => x.Id == tru.UUID && x.Kind == TypeDefKind.Record).Name;
        //else if (tru.Identifier == TruIdentifier.Enum)
        //    name = typeDefs.First(x => x.Id == tru.UUID && x.Kind == TypeDefKind.Enum).Name;

        else if (tru is TruComposite truComposite)
        {
            if (tru.Identifier == TruIdentifier.TypedList)
                name = GetTypeName(truComposite.SubTypes[0], typeDefs) + "[]";
            else if (tru.Identifier == TruIdentifier.TypedMap)
                name = "Map<" + GetTypeName(truComposite.SubTypes[0], typeDefs)
                        + "," + GetTypeName(truComposite.SubTypes[1], typeDefs)
                        + ">";
            else if (tru.Identifier == TruIdentifier.Tuple2 ||
                     tru.Identifier == TruIdentifier.Tuple3 ||
                     tru.Identifier == TruIdentifier.Tuple4 ||
                     tru.Identifier == TruIdentifier.Tuple5 ||
                     tru.Identifier == TruIdentifier.Tuple6 ||
                     tru.Identifier == TruIdentifier.Tuple7)
                name = "(" + String.Join(",", truComposite.SubTypes.Select(x => GetTypeName(x, typeDefs)))
                        + ")";
        }
        else
        {

            name = tru.Identifier switch
            {
                TruIdentifier.Dynamic => "object",
                TruIdentifier.Bool => "bool",
                TruIdentifier.Char => "char",
                TruIdentifier.DateTime => "DateTime",
                TruIdentifier.Decimal => "decimal",
                TruIdentifier.Float16 => "Float16",
                TruIdentifier.BFloat16 => "BFloat16",
                TruIdentifier.Float8E4M3 => "Float8E4M3",
                TruIdentifier.Float8E5M2 => "Float8E5M2",
                TruIdentifier.Float32 => "float",
                TruIdentifier.Float64 => "double",
                TruIdentifier.Int16 => "short",
                TruIdentifier.Int32 => "int",
                TruIdentifier.Int64 => "long",
                TruIdentifier.Int8 => "sbyte",
                TruIdentifier.String => "string",
                TruIdentifier.Map => "Map<object, object>",
                TruIdentifier.UInt16 => "ushort",
                TruIdentifier.UInt32 => "uint",
                TruIdentifier.UInt64 => "ulong",
                TruIdentifier.UInt8 => "byte",
                TruIdentifier.List => "object[]",
                TruIdentifier.Resource => "IResource",
                TruIdentifier.Record => "IRecord",
                _ => "object"
            };
        }

        if (name == null) return "object";

        return (tru.Nullable) ? name + "?" : name;
    }

    static string GetTensorElementName(TruIdentifier element) => element switch
    {
        TruIdentifier.Bool => "bool",
        TruIdentifier.UInt8 => "byte",
        TruIdentifier.Int8 => "sbyte",
        TruIdentifier.UInt16 => "ushort",
        TruIdentifier.Int16 => "short",
        TruIdentifier.UInt32 => "uint",
        TruIdentifier.Int32 => "int",
        TruIdentifier.UInt64 => "ulong",
        TruIdentifier.Int64 => "long",
        TruIdentifier.Float16 => "Float16",
        TruIdentifier.BFloat16 => "BFloat16",
        TruIdentifier.Float8E4M3 => "Float8E4M3",
        TruIdentifier.Float8E5M2 => "Float8E5M2",
        TruIdentifier.Float32 => "float",
        TruIdentifier.Float64 => "double",
        _ => throw new NotSupportedException($"{element} is not a tensor element type."),
    };

    /// <summary>
    /// The <c>[TensorShape(...)]</c> attribute that restates a declared tensor shape on a
    /// generated member, followed by a space, or an empty string when the descriptor is not a
    /// tensor or leaves its rank free. <paramref name="target"/> is the attribute target, for
    /// example <c>return</c>.
    /// <para>
    /// Only a member's own type can carry the attribute: a shape declared for the tensors inside
    /// a list, map or tuple has no place in C# and is left to the type definition.
    /// </para>
    /// </summary>
    public static string GetTensorShapeAttribute(Tru tru, string target = null)
    {
        if (tru is TruRagged ragged)
        {
            if (ragged.AnyRank)
                return "";

            // A ragged dimension is TensorShapeAttribute.Ragged (int.MinValue); -1 and every other
            // negative size is free.
            var raggedSizes = ragged.Sizes.Select(size =>
                size == TruRagged.RaggedSize ? "TensorShapeAttribute.Ragged"
                : size == TruRagged.FreeSize || size > int.MaxValue ? "-1"
                : size.ToString());

            return $"[{(target == null ? "" : target + ": ")}TensorShape({String.Join(", ", raggedSizes)})] ";
        }

        if (!(tru is TruTensor tensor) || tensor.AnyRank)
            return "";

        // The attribute takes signed sizes with -1 for a free one. A fixed size that an array
        // cannot have is no constraint a .NET value could meet, so it is written as free.
        var sizes = tensor.Sizes.Select(size =>
            size == TruTensor.FreeSize || size > int.MaxValue ? "-1" : size.ToString());

        return $"[{(target == null ? "" : target + ": ")}TensorShape({String.Join(", ", sizes)})] ";
    }

    static string GetArgumentDeclaration(ArgumentDef argument, TypeDef[] typeDefs, bool optional)
    {
        var type = optional ? argument.Type.ToNullable() : argument.Type;

        return GetTensorShapeAttribute(argument.Type) + GetTypeName(type, typeDefs) + " " + argument.Name
            + (optional ? " = null" : "");
    }

    public static string GetTypes(string url, string dir = null, bool tempDir = false, string username = null, string password = null, bool asyncSetters = false)
    {
        try
        {

            if (!urlRegex.IsMatch(url))
                throw new Exception("Invalid EP URL");

            var path = urlRegex.Split(url);
            var con = Warehouse.Default.Get<EpConnection>(path[1] + "://" + path[2], new EpConnectionContext()
            {
                AuthenticationMode = Security.Authority.AuthenticationMode.None,
                Identity = username
            }).Wait(10000);
            
            //ResourceContext(0, 
            //    new Map<string, object> { ["username"] = username,  ["password"] = password }, null, null)
            //    ).Wait(20000);

            if (con == null)
                throw new Exception("Can't connect to server");

            if (string.IsNullOrEmpty(dir))
                dir = path[2].Replace(":", "_");

            var typeDefs = con.GetLinkDefinitions(path[3]).Wait(60000);
            // no longer needed
            Warehouse.Default.Remove(con);

            var generatedFiles = typeDefs
                .Where(td => td.Kind == TypeDefKind.Resource
                    || td.Kind == TypeDefKind.Record
                    || td.Kind == TypeDefKind.Enum)
                .Select(td => GetGeneratedFileName(td.Name))
                .Append("Initialization.g.cs")
                .ToArray();

            if (generatedFiles.Distinct(StringComparer.OrdinalIgnoreCase).Count()
                != generatedFiles.Length)
                throw new InvalidDataException("The remote type definitions produce duplicate filenames.");

            var dstDir = new DirectoryInfo(tempDir ? Path.GetTempPath() + Path.DirectorySeparatorChar
                            + Misc.Global.GenerateCode(20) + Path.DirectorySeparatorChar + dir : dir);

            if (!dstDir.Exists)
                dstDir.Create();
            else
                DeletePreviouslyGeneratedFiles(dstDir);

            // make sources
            foreach (var td in typeDefs)
            {
                if (td.Kind == TypeDefKind.Resource)
                {
                    var source = GenerateClass(td, typeDefs, asyncSetters);
                    File.WriteAllText(
                        Path.Combine(dstDir.FullName, GetGeneratedFileName(td.Name)),
                        source);
                }
                else if (td.Kind == TypeDefKind.Record)
                {
                    var source = GenerateRecord(td, typeDefs);
                    File.WriteAllText(
                        Path.Combine(dstDir.FullName, GetGeneratedFileName(td.Name)),
                        source);
                }
                else if (td.Kind == TypeDefKind.Enum)
                {
                    var source = GenerateEnum(td, typeDefs);
                    File.WriteAllText(
                        Path.Combine(dstDir.FullName, GetGeneratedFileName(td.Name)),
                        source);
                }
            }

            // generate info class

            var mainClassName = typeDefs.FirstOrDefault().Name?.Split('.');

            var mainNamespace = mainClassName != null ? string.Join(".", mainClassName.Take(mainClassName.Length - 1)) : "Esiur";

            var typesFile = @"using System;
    namespace " + mainNamespace + @" { 
        public static class Initialization { 
            public static Type[] Resources {get;} = new Type[] { " +
                    string.Join(",", typeDefs.Where(x => x.Kind == TypeDefKind.Resource).Select(x => $"typeof({x.Name})"))
                + @" };
            public static Type[] Records { get; } = new Type[] { " +
                    string.Join(",", typeDefs.Where(x => x.Kind == TypeDefKind.Record).Select(x => $"typeof({x.Name})"))
                + @" };
            public static Type[] Enums { get; } = new Type[] { " +
                    string.Join(",", typeDefs.Where(x => x.Kind == TypeDefKind.Enum).Select(x => $"typeof({x.Name})"))
                + @" };
                    public static void RegisterTypes(Warehouse warehouse)
                    {
                        foreach(var type in Resources)
                            warehouse.RegisterProxyType(type);

                        foreach(var type in Records)
                            warehouse.RegisterProxyType(type);

                        foreach(var type in Enums)
                            warehouse.RegisterProxyType(type);
                    }
                \r\n } \r\n}";


            File.WriteAllText(Path.Combine(dstDir.FullName, "Initialization.g.cs"), typesFile);
            File.WriteAllLines(
                Path.Combine(dstDir.FullName, GeneratedFilesManifestName),
                generatedFiles);


            return dstDir.FullName;

        }
        catch
        {
            throw;
        }
    }

    internal static string GetGeneratedFileName(string typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName))
            throw new InvalidDataException("A remote type has no name.");

        var fileName = typeName + ".g.cs";
        if (!string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal)
            || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidDataException(
                $"Remote type name '{typeName}' cannot be used as a safe generated filename.");

        return fileName;
    }

    internal static void DeletePreviouslyGeneratedFiles(DirectoryInfo destination)
    {
        var manifestPath = Path.Combine(destination.FullName, GeneratedFilesManifestName);
        if (!File.Exists(manifestPath))
            return;

        foreach (var entry in File.ReadAllLines(manifestPath))
        {
            var fileName = entry.Trim();
            if (!fileName.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase)
                || !string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal)
                || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                continue;

            var generatedPath = Path.Combine(destination.FullName, fileName);
            if (File.Exists(generatedPath))
                File.Delete(generatedPath);
        }
    }

    internal static string GenerateClass(RemoteTypeDef typeDef, TypeDef[] typeDefs, bool asyncSetters)
    {
        EnsureGeneratable(typeDef, typeDefs);

        var cls = typeDef.Name.Split('.');

        var nameSpace = string.Join(".", cls.Take(cls.Length - 1));
        var className = cls.Last();

        var rt = new StringBuilder();

        rt.AppendLine("using System;\r\nusing Esiur.Resource;\r\nusing Esiur.Core;\r\nusing Esiur.Data;\r\nusing Esiur.Data.Types;\r\nusing Esiur.Protocol;");
        rt.AppendLine("#nullable enable");

        rt.AppendLine($"namespace {nameSpace} {{");

        if (typeDef.Annotations != null)
        {
            foreach (var ann in typeDef.Annotations)
            {
                rt.AppendLine($"[Annotation({ToLiteral(ann.Key)}, {ToLiteral(ann.Value)})]");
            }
        }


        rt.AppendLine($"[Remote({ToLiteral(typeDef.Name)}, {ToLiteral(typeDef.Domain ?? "")})]");
        //rt.AppendLine($"[TypeId(\"{typeDef.Id.Data.ToHex(0, 16, null)}\")]");

        // extends
        if (typeDef.ParentTypeId == null)
            rt.AppendLine($"public class {className} : EpResource {{");
        else
            rt.AppendLine($"public class {className} : {typeDefs.First(x => x.Id == typeDef.ParentTypeId && x.Kind == TypeDefKind.Resource).Name} {{");


        rt.AppendLine($"public {className}(EpConnection connection, uint instanceId, ulong age, string link) : base(connection, instanceId, age, link) {{}}");
        rt.AppendLine($"public {className}() {{}}");

        foreach (var f in typeDef.Functions)
        {
            if (f.Inherited)
                continue;

            var rtTypeName = GetTypeName(f.ReturnType, typeDefs);
            var isStream = f.StreamMode != StreamMode.None;
            var replyType = isStream ? "AsyncStreamReply" : "AsyncReply";

            var positionalArgs = f.Arguments.Where((x) => !x.Optional).ToArray();
            var optionalArgs = f.Arguments.Where((x) => x.Optional).ToArray();

            if (f.Annotations != null)
            {
                foreach (var kv in f.Annotations)
                {
                    rt.AppendLine($"[Annotation({ToLiteral(kv.Key)}, {ToLiteral(kv.Value)})]");
                }
            }

            if (isStream)
                rt.AppendLine($"[Stream(StreamMode.{f.StreamMode}, Pausable = {f.Pausable.ToString().ToLowerInvariant()})]");

            var returnShape = GetTensorShapeAttribute(f.ReturnType, "return");

            if (returnShape.Length > 0)
                rt.AppendLine(returnShape.TrimEnd());

            if (f.IsStatic)
            {

                rt.Append($"[Export] public static {replyType}<{rtTypeName}> {f.Name}(EpConnection connection");

                if (positionalArgs.Length > 0)
                    rt.Append(", " +
                        String.Join(", ", positionalArgs.Select((a) => GetArgumentDeclaration(a, typeDefs, false))));

                if (optionalArgs.Length > 0)
                    rt.Append(", " +
                        String.Join(", ", optionalArgs.Select((a) => GetArgumentDeclaration(a, typeDefs, true))));

            }
            else
            {
                rt.Append($"[Export] public {replyType}<{rtTypeName}> {f.Name}(");

                if (positionalArgs.Length > 0)
                    rt.Append(
                        String.Join(", ", positionalArgs.Select((a) => GetArgumentDeclaration(a, typeDefs, false))));

                if (optionalArgs.Length > 0)
                {
                    if (positionalArgs.Length > 0) rt.Append(",");

                    rt.Append(
                        String.Join(", ", optionalArgs.Select((a) => GetArgumentDeclaration(a, typeDefs, true))));
                }
            }

            rt.AppendLine(") {");

            rt.AppendLine(
               $"var args = new Map<byte, object>(){{{String.Join(", ", positionalArgs.Select((e) => "[" + e.Index + "] = " + e.Name))}}};");

            foreach (var a in optionalArgs)
            {
                rt.AppendLine(
                    $"if ({a.Name} != null) args[{a.Index}] = {a.Name};");
            }

            if (isStream)
            {
                if (f.IsStatic)
                    rt.AppendLine($"return connection.StaticStreamCallByName<{rtTypeName}>({ToLiteral(typeDef.Name)}, {ToLiteral(f.Name)}, {f.Index}, args, StreamMode.{f.StreamMode}); }}");
                else
                    rt.AppendLine($"return _InvokeStream<{rtTypeName}>(_FunctionIndex({ToLiteral(f.Name)}, {f.Index}), args); }}");

                continue;
            }

            rt.AppendLine($"var rt = new AsyncReply<{rtTypeName}>();");

            // Members are bound by name at run time: the index below is only the fast path for a
            // definition that has not changed since this proxy was generated.
            if (f.IsStatic)
                rt.AppendLine($"connection.StaticCallByName({ToLiteral(typeDef.Name)}, {ToLiteral(f.Name)}, {f.Index}, args)");
            else
                rt.AppendLine($"_Invoke(_FunctionIndex({ToLiteral(f.Name)}, {f.Index}), args)");

            rt.AppendLine($".Then(x => rt.Trigger(_Cast<{rtTypeName}>(x)))");
            rt.AppendLine($".Error(x => rt.TriggerError(x))");
            rt.AppendLine($".Chunk(x => rt.TriggerChunk(x));");
            rt.AppendLine("return rt; }");
        }


        foreach (var p in typeDef.Properties)
        {
            if (p.Inherited)
                continue;

            if (p.Annotations != null)
            {
                foreach (var ann in p.Annotations)
                {
                    rt.AppendLine($"[Annotation({ToLiteral(ann.Key)}, {ToLiteral(ann.Value)})]");
                }
            }

            var ptTypeName = GetTypeName(p.ValueType, typeDefs);
            rt.AppendLine($"[Export] {GetTensorShapeAttribute(p.ValueType)}public {ptTypeName} {p.Name} {{");
            rt.AppendLine($"get => _Cast<{ptTypeName}>(_PropertyValue({ToLiteral(p.Name)}, {p.Index}));");
            if (asyncSetters)
                rt.AppendLine($"set => SetResourcePropertyAsync(_PropertyIndex({ToLiteral(p.Name)}, {p.Index}), value);");
            else
                rt.AppendLine($"set => SetResourceProperty(_PropertyIndex({ToLiteral(p.Name)}, {p.Index}), value);");
            rt.AppendLine("}");
        }

        foreach (var c in typeDef.Constants)
        {
            if (c.Inherited)
                continue;

            if (c.Annotations != null)
            {
                foreach (var ann in c.Annotations)
                    rt.AppendLine($"[Annotation({ToLiteral(ann.Key)}, {ToLiteral(ann.Value)})]");
            }

            var ctTypeName = GetTypeName(c.ValueType, typeDefs);
            rt.AppendLine($"[Export] public const {ctTypeName} {c.Name} = {ToConstantLiteral(c.Value, typeDef.Name, c.Name)};");
        }


        if (typeDef.Events.Length > 0)
        {

            // Occurrences arrive with the node's current event index; the base class resolves the
            // name from the current definition and this dispatches by name, so a renumbered
            // definition still raises the right event.
            rt.AppendLine("protected override void _EmitEventByName(string name, object args) {");
            rt.AppendLine("switch (name) {");

            var eventsList = new StringBuilder();

            foreach (var e in typeDef.Events)
            {
                var etTypeName = GetTypeName(e.ArgumentType, typeDefs);
                rt.AppendLine($"case {ToLiteral(e.Name)}: {e.Name}?.Invoke(_Cast<{etTypeName}>(args)); break;");

                if (e.Annotations != null)
                {
                    foreach (var ann in e.Annotations)
                        eventsList.AppendLine($"[Annotation({ToLiteral(ann.Key)}, {ToLiteral(ann.Value)})]");
                }

                eventsList.AppendLine($"[Export] {GetTensorShapeAttribute(e.ArgumentType)}public event ResourceEventHandler<{etTypeName}> {e.Name};");
            }

            rt.AppendLine("}");
            rt.AppendLine("base._EmitEventByName(name, args);");
            rt.AppendLine("}");

            rt.AppendLine(eventsList.ToString());

        }

        rt.AppendLine("\r\n}\r\n}");

        return rt.ToString();
    }

}
