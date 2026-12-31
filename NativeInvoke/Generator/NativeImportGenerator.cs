//#define DEBUG_GENERATOR // uncomment to enable debugging

namespace NativeInvoke.Generator;

[Generator]
public sealed class NativeImportGenerator : IIncrementalGenerator
{
  private static readonly HashSet<string> ContextualKeywordsThatNeedEscaping;
  private readonly bool _libraryImportMode;

  public NativeImportGenerator() : this(false) { }

  internal NativeImportGenerator(bool libraryImportMode)
  {
    _libraryImportMode = libraryImportMode;
  }

  static NativeImportGenerator()
  {
    // NOTE: This set is unnecessary (but just in case)...
    ContextualKeywordsThatNeedEscaping = new HashSet<string>(StringComparer.Ordinal)
    {
      // Query keywords
      "from", "where", "select", "group", "into", "orderby", "join", "on", "equals", "by",
      "ascending", "descending", "let",
      // Async keywords
      "async", "await",
      // Other contextual keywords
      "when", "yield", "partial", "file", "required", "init", "set", "get", "add", "remove",
      "nameof", "var", "dynamic", "field"
    };
  }

  public void Initialize(IncrementalGeneratorInitializationContext context)
  {
    // Incremental source generator is awesome
    var properties = context.SyntaxProvider
      .CreateSyntaxProvider(
        static (node, _) => node is PropertyDeclarationSyntax { AttributeLists.Count: > 0 },
        static (ctx, _) => (PropertyDeclarationSyntax)ctx.Node)
      .Where(static p => p.AttributeLists.Count > 0);

    var compilationAndProps = context.CompilationProvider.Combine(properties.Collect());

    context.RegisterSourceOutput(compilationAndProps, (spc, source) =>
    {
      var (compilation, propDecls) = source;
      if (propDecls.IsDefaultOrEmpty) return;

      var nativeImportAttr = compilation.GetTypeByMetadataName(typeof(NativeImportAttribute).FullName!);
      var nativeImportMethodAttr = compilation.GetTypeByMetadataName(typeof(NativeImportMethodAttribute).FullName!);
      if (nativeImportAttr is null || nativeImportMethodAttr is null) return; // Ensure we have our attributes

      // C# 15 updated memory safety rules change the meaning of 'unsafe' on type
      // declarations (now an error) and make member-level 'unsafe' a requires-unsafe
      // contract. Detect the opt-in so generated code matches the consumer's rules.
      var updatedMemorySafetyRules = HasUpdatedMemorySafetyRulesFeature(compilation);

      foreach (var propDecl in propDecls)
      {
        var model = compilation.GetSemanticModel(propDecl.SyntaxTree);
        if (model.GetDeclaredSymbol(propDecl) is not { } propSymbol) continue;

        // Properly identify, ensure it is indeed our specific attribute (not an alias with the same name)
        var attr = propSymbol.GetAttributes()
          .FirstOrDefault(a => SymbolEqualityComparer.Default.Equals(a.AttributeClass, nativeImportAttr));
        if (attr is null) continue; // Bail out if the property is not annotated with our attribute

        GenerateForProperty(spc, compilation, propSymbol, attr, nativeImportMethodAttr, updatedMemorySafetyRules, _libraryImportMode);
      }
    });
  }

  // The feature flag reaches the compiler via /features: and is stored on the parse
  // options of every syntax tree — the authoritative channel. build_property.Features
  // via .editorconfig is unreliable for this: ';' starts an .editorconfig comment, so
  // multi-value <Features> lists get truncated before analyzers can read them.
  private static bool HasUpdatedMemorySafetyRulesFeature(Compilation compilation)
  {
    foreach (var tree in compilation.SyntaxTrees)
    {
      if (tree.Options.Features.Any(static f => f.Key == "updated-memory-safety-rules"))
        return true;
    }
    return false;
  }

  private static void GenerateForProperty(
    SourceProductionContext spc,
    Compilation compilation,
    IPropertySymbol prop,
    AttributeData pAttr,
    INamedTypeSymbol nativeImportMethodAttr,
    bool updatedMemorySafetyRules,
    bool libraryImportMode)
  {
    var containingType = prop.ContainingType;

    var useLibraryImportArgument = pAttr.NamedArguments.FirstOrDefault(static kv => kv.Key == nameof(NativeImportAttribute.UseLibraryImport));
    var useLibraryImport = useLibraryImportArgument.Value.Value is bool useLibraryImportValue && useLibraryImportValue;
    if (useLibraryImport != libraryImportMode) return;

    // Containing type must be partial
    if (!IsPartial(containingType))
    {
      spc.ReportDiagnostic(Diagnostic.Create(
        Diagnostics.TypeMustBePartial,
        prop.Locations[0],
        containingType.Name));
      return;
    }

    // Property must be static partial definition
    if (!prop.IsStatic || !prop.IsPartialDefinition)
    {
      spc.ReportDiagnostic(Diagnostic.Create(
        Diagnostics.PropertyMustBeStaticPartial,
        prop.Locations[0],
        prop.Name));
      return;
    }

    // Property type must be interface
    if (prop.Type.TypeKind != TypeKind.Interface)
    {
      spc.ReportDiagnostic(Diagnostic.Create(
        Diagnostics.PropertyTypeMustBeInterface,
        prop.Locations[0],
        prop.Name));
      return;
    }

    var iface = (INamedTypeSymbol)prop.Type;

#if DEBUG_GENERATOR
    Debugger.Launch();
#endif

    // Validate library name is provided
    if (pAttr.ConstructorArguments.Length == 0)
    {
      spc.ReportDiagnostic(Diagnostic.Create(
        Diagnostics.MissingLibraryName,
        prop.Locations[0]));
      return;
    }
    var libraryName = pAttr.ConstructorArguments[0].Value as string;
    if (string.IsNullOrEmpty(libraryName))
    {
      spc.ReportDiagnostic(Diagnostic.Create(
        Diagnostics.MissingLibraryName,
        prop.Locations[0]));
      return;
    }

    // Attribute data
    NativeImportAttribute nativeImportAttr;
    {
      var temp = new NativeImportAttribute(string.Empty); // Temporary instance to get the default values
      var enforceBlittable = SafeGetNamedArgument(pAttr, nameof(NativeImportAttribute.EnforceBlittable), spc, prop.Locations[0], temp.EnforceBlittable);
      var explicitOnly = SafeGetNamedArgument(pAttr, nameof(NativeImportAttribute.ExplicitOnly), spc, prop.Locations[0], temp.ExplicitOnly);
      var inherited = SafeGetNamedArgument(pAttr, nameof(NativeImportAttribute.Inherited), spc, prop.Locations[0], temp.Inherited);
      var lazy = SafeGetNamedArgument(pAttr, nameof(NativeImportAttribute.Lazy), spc, prop.Locations[0], temp.Lazy);
      var useLibraryImportSetting = SafeGetNamedArgument(pAttr, nameof(NativeImportAttribute.UseLibraryImport), spc, prop.Locations[0], temp.UseLibraryImport);
      var defaultCc = SafeGetNamedArgument(pAttr, nameof(NativeImportAttribute.CallingConvention), spc, prop.Locations[0], temp.CallingConvention);
      var suppressGCTransition = SafeGetNamedArgument(pAttr, nameof(NativeImportAttribute.SuppressGCTransition), spc, prop.Locations[0], temp.SuppressGCTransition);
      var symbolPrefix = SafeGetNamedArgument(pAttr, nameof(NativeImportAttribute.SymbolPrefix), spc, prop.Locations[0], temp.SymbolPrefix);
      var symbolSuffix = SafeGetNamedArgument(pAttr, nameof(NativeImportAttribute.SymbolSuffix), spc, prop.Locations[0], temp.SymbolSuffix);
      nativeImportAttr = new NativeImportAttribute(libraryName!)
      {
        EnforceBlittable = enforceBlittable,
        ExplicitOnly = explicitOnly,
        Inherited = inherited,
        Lazy = lazy,
        UseLibraryImport = useLibraryImportSetting,
        CallingConvention = defaultCc,
        SuppressGCTransition = suppressGCTransition,
        SymbolPrefix = symbolPrefix ?? string.Empty,
        SymbolSuffix = symbolSuffix ?? string.Empty
      };
    }

    // Methods
    var methods = new List<MethodData>();
    var seenMethods = new HashSet<string>(StringComparer.Ordinal); // Track seen method signatures to handle duplicates from interface hierarchy

    // Collect interfaces to process based on Inherited setting
    var interfacesToProcess = new List<INamedTypeSymbol> { iface };
    if (nativeImportAttr.Inherited)
    {
      // Add all inherited interfaces (iface.AllInterfaces returns all interfaces this interface inherits from)
      interfacesToProcess.AddRange(iface.AllInterfaces);
    }

    foreach (var member in interfacesToProcess.SelectMany(static currentIface => currentIface.GetMembers()))
    {
      if (member is not IMethodSymbol
          {
            MethodKind: MethodKind.Ordinary,
            IsAbstract: true // Skip C# 8 default interface implementations (methods with body)
          } method)
      {
        continue;
      }

      // Create a unique signature key to detect duplicates from interface hierarchy
      // Format: ReturnType|MethodName|ParamType1,ParamType2,...
      var signatureKey = BuildMethodSignatureKey(method);
      if (!seenMethods.Add(signatureKey)) continue; // Skip if already seen (duplicate from hierarchy)

      // Properly identify, ensure it is indeed our specific attribute (not an alias with the same name)
      var mAttr = method.GetAttributes()
        .FirstOrDefault(a => SymbolEqualityComparer.Default.Equals(a.AttributeClass, nativeImportMethodAttr));
      string? entryPoint = null;
      int? ordinal = null;
      var shouldInclude = true;
      if (mAttr is not null) // Attribute is not present
      {
        if (mAttr.ConstructorArguments.Length > 0) // Attribute provided with arguments
        {
          var argValue = mAttr.ConstructorArguments[0].Value;
          if (argValue is int o)
          {
            ordinal = o;
          }
          else
          {
            // Treat both null and empty strings as explicit exclusion
            entryPoint = argValue as string; // may be null
            shouldInclude = !string.IsNullOrEmpty(entryPoint);
          }
        }
      }
      else if (nativeImportAttr.ExplicitOnly) // Include only if the attribute is present
      {
        shouldInclude = false;
      }

      // Reconstruct the method attribute and create method data
      var name = $"{method.Name}_{Guid.NewGuid():N}"; // Append a Guid to prevent name collisions for overloaded functions
      entryPoint = shouldInclude ? ResolveMethodEntryPoint(entryPoint, method.Name, nativeImportAttr.SymbolPrefix, nativeImportAttr.SymbolSuffix) : string.Empty;
      // Reminder: nativeImportAttr.* are the fallback defaults (resolved later), but here we use nullable to mean "not specified"
      var cc = SafeGetNamedArgument<CallingConvention?>(mAttr, nameof(NativeImportMethodAttribute.CallingConvention), spc, method.Locations[0], null);
      var suppressGCTransition = SafeGetNamedArgument<bool?>(mAttr, nameof(NativeImportMethodAttribute.SuppressGCTransition), spc, method.Locations[0], null);
      var enforceBlittable = SafeGetNamedArgument<bool?>(mAttr, nameof(NativeImportMethodAttribute.EnforceBlittable), spc, method.Locations[0], null);
      var attr = ordinal.HasValue
        ? new NativeImportMethodAttribute(ordinal.Value)
        : new NativeImportMethodAttribute(entryPoint);
      if (cc.HasValue) attr.CallingConvention = cc.Value;
      if (suppressGCTransition.HasValue) attr.SuppressGCTransition = suppressGCTransition.Value;
      if (enforceBlittable.HasValue) attr.EnforceBlittable = enforceBlittable.Value;
      methods.Add(
        new MethodData(
          method, attr,
          name, entryPoint,
          cc ?? nativeImportAttr.CallingConvention,
          suppressGCTransition ?? nativeImportAttr.SuppressGCTransition,
          enforceBlittable ?? nativeImportAttr.EnforceBlittable,
          shouldInclude
        )
      );
    }

    // Blittability check - collect all errors before returning
    //if (nativeImportAttr.EnforceBlittable) // global flag
    {
      var hasBlittabilityErrors = false;
      foreach (var data in methods)
      {
        if (!data.EnforceBlittable) continue; // Check per-method override (effective value)
        var m = data.Method;
        if (!IsBlittable(m.ReturnType) || m.Parameters.Any(static p => !IsBlittable(p.Type)))
        {
          spc.ReportDiagnostic(Diagnostic.Create(
            Diagnostics.NonBlittableSignature,
            m.Locations[0],
            $"{iface.Name}.{m.Name}"));
          hasBlittabilityErrors = true;
        }
      }
      // Exit early if there are blittability errors
      if (hasBlittabilityErrors)
      {
        return;
      }
    }

    // Check if we have any included methods for generation
    var includedMethods = methods.Where(static m => m.ShouldInclude).ToArray();
    if (includedMethods.Length > 0) // Process if we have any included methods
    {
      var source = libraryImportMode
        ? GenerateLibraryImportSource(spc, containingType, prop, iface, methods.ToArray(), nativeImportAttr)
        : GenerateSource(containingType, prop, iface, methods.ToArray(), nativeImportAttr, updatedMemorySafetyRules);
      var formattedSource = FormatSourceCode(source);
      // Generate a file per container type
      spc.AddSource($"{containingType.Name}.{prop.Name}-{Guid.NewGuid():N}.g.cs", formattedSource); // Append Guid to avoid collisions, just in case
    }
    else
    {
      // Report warning for empty interfaces
      spc.ReportDiagnostic(Diagnostic.Create(
        Diagnostics.EmptyInterface,
        prop.Locations[0],
        iface.Name));
    }
  }

  private static string ResolveMethodEntryPoint(string? entryPoint, string methodName, string? symbolPrefix, string? symbolSuffix)
  {
    if (!string.IsNullOrEmpty(entryPoint)) return entryPoint!; // Use explicit entry point
    return $"{symbolPrefix ?? ""}{methodName}{symbolSuffix ?? ""}";
  }

  private static string FormatSourceCode(string sourceCode)
  {
#if NATIVEINVOKE_BUILD_TASK
    return sourceCode;
#else
    try
    {
      // Parse the source code into a syntax tree
      var syntaxTree = CSharpSyntaxTree.ParseText(sourceCode);
      var root = syntaxTree.GetCompilationUnitRoot();

      // Apply basic normalization using syntax tree normalization
      // This provides basic formatting without requiring Workspaces assembly
      var normalizedRoot = root.NormalizeWhitespace();

      return normalizedRoot.ToFullString();
    }
    catch
    {
      // If formatting fails, return the original source code
      return sourceCode;
    }
#endif
  }

  private static string BuildMethodSignatureKey(IMethodSymbol method)
  {
    // Build a unique key for the method signature to detect duplicates from interface hierarchy
    // Format: ReturnType|MethodName|ParamType1;ParamType2;...
    var sb = new StringBuilder();
    sb.Append(method.ReturnType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
    sb.Append('|');
    sb.Append(method.Name);
    sb.Append('|');
    sb.Append(string.Join(";", method.Parameters.Select(static p => p.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))));
    return sb.ToString();
  }

  private static string GenerateSource(
    INamedTypeSymbol type,
    IPropertySymbol prop,
    INamedTypeSymbol iface,
    MethodData[] methods,
    NativeImportAttribute nativeImportAttr,
    bool updatedMemorySafetyRules)
  {
    if (methods.Length <= 0) return string.Empty;

    var sb = new StringBuilder(); // TODO: Switch to IndentedTextWriter (to fix nested indentation in Emit*)

    sb.AppendLine("// <auto-generated />");
    sb.AppendLine();

    var ns = type.ContainingNamespace.IsGlobalNamespace ? null : type.ContainingNamespace.ToDisplayString();
    if (ns is not null)
    {
      sb.Append("namespace ").Append(ns).AppendLine(";"); // C# 10 (file-scoped namespace)
      sb.AppendLine();
    }

    // 1. Collect the hierarchy (from target type up to its outermost parent)
    var typeStack = new Stack<INamedTypeSymbol>();
    var current = type;
    while (current is not null)
    {
      typeStack.Push(current);
      current = current.ContainingType;
    }

    var indentLevel = 0;
    string Indent() => new(' ', indentLevel * 4);

    // 2. Open nested type wrappers
    while (typeStack.Count > 0)
    {
      var t = typeStack.Pop();
      var acc = GetAccessibilityString(t);
      var kind = GetTypeKind(t);
      // NOTE: Using MinimallyQualifiedFormat captures generic parameters correctly
      var name = t.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
      sb.Append(Indent()).AppendLine($"{acc}partial {kind} {name}");
      sb.Append(Indent()).AppendLine("{");
      indentLevel++;
    }

    // 3. The property
    var innerImplName = $"__Impl_{prop.Name}_{Guid.NewGuid():N}"; // Append Guid to avoid collisions, just in case
    var propAcc = GetAccessibilityString(prop);
    sb.Append(Indent()).AppendLine($"{propAcc}static partial {iface.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)} {prop.Name} => field ??= new {innerImplName}();"); // C# 14 (compiler synthesized backing field)
    sb.AppendLine();

    // 4. Generate inner implementation
    // TODO/CONS: Use C# 11 file-local type (must be defined at top-level)
    // Under updated memory safety rules 'unsafe' on a type declaration is an error (CS9377);
    // unsafe contexts are provided by explicit blocks at the actual memory-access sites instead.
    sb.Append(Indent()).AppendLine($"private sealed {(updatedMemorySafetyRules ? string.Empty : "unsafe ")}class {innerImplName} : {iface.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}");
    sb.Append(Indent()).AppendLine("{");

    var innerIndent = Indent() + "    ";
    sb.Append(innerIndent).AppendLine("private static readonly nint __lib;"); // C# 9 (enhanced IntPtr)

    // NOTE: EmitLazy/Eager logic needs to handle the increased indentation to look clean
    var lazy = nativeImportAttr.Lazy;
    if (lazy)
    {
      sb.Append(innerIndent).AppendLine($"static {innerImplName}() {{ if (!global::System.Runtime.InteropServices.NativeLibrary.TryLoad({nativeImportAttr.LibraryName.Literal}, out __lib)) {{ throw new global::System.DllNotFoundException({nativeImportAttr.LibraryName.Literal}); }} }}");
      EmitLazy(sb, methods, nativeImportAttr, innerImplName, updatedMemorySafetyRules);
    }
    else
    {
      EmitEager(sb, methods, nativeImportAttr, innerImplName, updatedMemorySafetyRules);
    }

    foreach (var data in methods)
    {
      var m = data.Method;
      var ret = m.ReturnType.ToDisplayString();
      var paramsList = string.Join(", ", m.Parameters.Select(static p => $"{p.Type.ToDisplayString()} {EscapeParameterName(p)}"));
      var argsList = string.Join(", ", m.Parameters.Select(static p => EscapeParameterName(p)));

      if (data.ShouldInclude)
      {
        if (!lazy) sb.Append(innerIndent).AppendLine("[global::System.Runtime.CompilerServices.MethodImplAttribute(global::System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]");
        sb.Append(innerIndent).AppendLine($"public {ret} {m.Name}({paramsList})");
        sb.Append(innerIndent).AppendLine("{");
        if (lazy) sb.AppendLine($"{innerIndent}    __Ensure_{data.Name}();");
        // Function pointer invocation requires an unsafe context under both rule sets
        if (updatedMemorySafetyRules)
        {
          sb.AppendLine($"{innerIndent}    unsafe");
          sb.AppendLine($"{innerIndent}    {{");
          sb.AppendLine($"{innerIndent}        {(m.ReturnsVoid ? string.Empty : "return ")}__fp_{data.Name}({argsList});");
          sb.AppendLine($"{innerIndent}    }}");
        }
        else
        {
          sb.Append(innerIndent).Append("    ");
          if (!m.ReturnsVoid) sb.Append("return ");
          sb.AppendLine($"__fp_{data.Name}({argsList});");
        }
        sb.Append(innerIndent).AppendLine("}");
      }
      else
      {
        // Generate throw null stub for excluded methods
        sb.Append(innerIndent).AppendLine($"public {ret} {m.Name}({paramsList}) => throw null;");
      }
    }

    // 4. Close all braces
    sb.Append(Indent()).AppendLine("}"); // Close __Impl
    while (indentLevel > 0)
    {
      indentLevel--;
      sb.Append(Indent()).AppendLine("}"); // Close nested types
    }

    return sb.ToString();
  }

  private static string GenerateLibraryImportSource(
    SourceProductionContext context,
    INamedTypeSymbol type,
    IPropertySymbol prop,
    INamedTypeSymbol iface,
    MethodData[] methods,
    NativeImportAttribute nativeImportAttr)
  {
    foreach (var data in methods.Where(static m => m.ShouldInclude))
    {
      var method = data.Method;
      string? unsupportedReason = method.Arity > 0
        ? "generic methods are not supported by LibraryImport"
        : TypeContainsTypeParameter(method.ReturnType) || method.Parameters.Any(static p => TypeContainsTypeParameter(p.Type))
          ? "generic type parameters in signatures are not supported by LibraryImport"
        : method.IsVararg
          ? "variadic methods are not supported by LibraryImport"
          : method.ReturnsByRef || method.ReturnsByRefReadonly
            ? "by-reference returns are not supported"
            : method.Parameters.Any(static p => p.IsParams)
              ? "params parameters are not supported"
              : null;

      if (unsupportedReason is not null)
      {
        context.ReportDiagnostic(Diagnostic.Create(
          Diagnostics.UnsupportedLibraryImportSignature,
          method.Locations[0],
          $"{iface.Name}.{method.Name}",
          unsupportedReason));
        return string.Empty;
      }
    }

    var sb = new StringBuilder();
    sb.AppendLine("// <auto-generated />");
    sb.AppendLine();

    var ns = type.ContainingNamespace.IsGlobalNamespace ? null : type.ContainingNamespace.ToDisplayString();
    if (ns is not null)
    {
      sb.Append("namespace ").Append(ns).AppendLine(";");
      sb.AppendLine();
    }

    var typeStack = new Stack<INamedTypeSymbol>();
    for (var current = type; current is not null; current = current.ContainingType)
    {
      typeStack.Push(current);
    }

    var indentLevel = 0;
    string Indent() => new(' ', indentLevel * 4);
    while (typeStack.Count > 0)
    {
      var current = typeStack.Pop();
      sb.Append(Indent()).AppendLine(
        $"{GetAccessibilityString(current)}partial {GetTypeKind(current)} {current.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}");
      sb.Append(Indent()).AppendLine("{");
      indentLevel++;
    }

    var ifaceName = iface.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
    var implementationName = $"__Impl_{prop.Name}";
    var importsName = $"__Imports_{prop.Name}";
    var innerIndent = Indent() + "    ";

    sb.Append(Indent()).AppendLine(
      $"{GetAccessibilityString(prop)}static partial {ifaceName} {EscapeIdentifier(prop.Name)} => field ??= new {implementationName}();");
    sb.AppendLine();
    sb.Append(Indent()).AppendLine($"private sealed class {implementationName} : {ifaceName}");
    sb.Append(Indent()).AppendLine("{");

    var importIndex = 0;
    foreach (var data in methods)
    {
      var method = data.Method;
      var returnType = method.ReturnType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
      var parameterDeclarations = string.Join(", ", method.Parameters.Select(GetParameterDeclaration));
      var parameterNames = string.Join(", ", method.Parameters.Select(GetParameterArgument));
      var importMethodName = $"__Import_{importIndex++}";
      var methodIsUnsafe = TypeContainsUnsafe(method.ReturnType) || method.Parameters.Any(static p => TypeContainsUnsafe(p.Type));

      if (!data.ShouldInclude)
      {
        sb.Append(innerIndent).AppendLine(
          $"public {(methodIsUnsafe ? "unsafe " : string.Empty)}{returnType} {EscapeIdentifier(method.Name)}({parameterDeclarations}) => throw null;");
        continue;
      }

      sb.Append(innerIndent).AppendLine($"public {(methodIsUnsafe ? "unsafe " : string.Empty)}{returnType} {EscapeIdentifier(method.Name)}({parameterDeclarations})");
      sb.Append(innerIndent).AppendLine("{");
      sb.Append(innerIndent).Append("    ");
      if (!method.ReturnsVoid) sb.Append("return ");
      sb.Append(importsName).Append('.').Append(importMethodName).Append('(').Append(parameterNames).AppendLine(");");
      sb.Append(innerIndent).AppendLine("}");
    }

    sb.Append(Indent()).AppendLine("}");
    sb.AppendLine();
    sb.Append(Indent()).AppendLine($"private static partial class {importsName}");
    sb.Append(Indent()).AppendLine("{");

    importIndex = 0;
    foreach (var data in methods)
    {
      var methodIndex = importIndex++;
      if (!data.ShouldInclude) continue;

      var method = data.Method;
      var methodIsUnsafe = TypeContainsUnsafe(method.ReturnType) || method.Parameters.Any(static p => TypeContainsUnsafe(p.Type));
      var returnType = method.ReturnType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
      var parameterDeclarations = string.Join(", ", method.Parameters.Select(GetParameterDeclaration));
      var entryPoint = data.Attribute.Ordinal is int ordinal ? $"#{ordinal}" : data.EntryPoint;

      sb.Append(innerIndent).AppendLine(
        $"[global::System.Runtime.InteropServices.LibraryImport({nativeImportAttr.LibraryName.Literal}, EntryPoint = {entryPoint.Literal})]");
      if (data.CallingConvention != CallingConvention.Winapi)
      {
        var callConvType = data.CallingConvention switch
        {
          CallingConvention.Cdecl => "CallConvCdecl",
          CallingConvention.StdCall => "CallConvStdcall",
          CallingConvention.ThisCall => "CallConvThiscall",
          CallingConvention.FastCall => "CallConvFastcall",
          _ => null
        };
        if (callConvType is null)
        {
          context.ReportDiagnostic(Diagnostic.Create(
            Diagnostics.UnsupportedLibraryImportSignature,
            method.Locations[0],
            $"{iface.Name}.{method.Name}",
            $"calling convention '{data.CallingConvention}' is not supported by LibraryImport"));
          return string.Empty;
        }

        sb.Append(innerIndent).AppendLine(
          $"[global::System.Runtime.InteropServices.UnmanagedCallConv(CallConvs = new[] {{ typeof(global::System.Runtime.CompilerServices.{callConvType}) }})]");
      }
      if (data.SuppressGCTransition)
      {
        sb.Append(innerIndent).AppendLine("[global::System.Runtime.InteropServices.SuppressGCTransition]");
      }

      sb.Append(innerIndent).AppendLine(
        $"internal static {(methodIsUnsafe ? "unsafe " : string.Empty)}partial {returnType} __Import_{methodIndex}({parameterDeclarations});");
      sb.AppendLine();
    }

    sb.Append(Indent()).AppendLine("}");
    while (indentLevel > 0)
    {
      indentLevel--;
      sb.Append(Indent()).AppendLine("}");
    }

    return sb.ToString();
  }

  private static string GetParameterDeclaration(IParameterSymbol parameter)
  {
    var modifier = parameter.RefKind switch
    {
      RefKind.Ref => "ref ",
      RefKind.Out => "out ",
      RefKind.In or RefKind.RefReadOnlyParameter => "in ",
      _ => string.Empty
    };
    return $"{modifier}{parameter.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)} {EscapeParameterName(parameter)}";
  }

  private static string GetParameterArgument(IParameterSymbol parameter)
  {
    var modifier = parameter.RefKind switch
    {
      RefKind.Ref => "ref ",
      RefKind.Out => "out ",
      RefKind.In or RefKind.RefReadOnlyParameter => "in ",
      _ => string.Empty
    };
    return modifier + EscapeParameterName(parameter);
  }

  private static bool TypeContainsUnsafe(ITypeSymbol type)
  {
    if (type is IPointerTypeSymbol or IFunctionPointerTypeSymbol) return true;
    if (type is IArrayTypeSymbol array) return TypeContainsUnsafe(array.ElementType);
    return type is INamedTypeSymbol namedType &&
      namedType.TypeArguments.Any(TypeContainsUnsafe);
  }

  private static bool TypeContainsTypeParameter(ITypeSymbol type)
  {
    if (type is ITypeParameterSymbol) return true;
    if (type is IPointerTypeSymbol pointer) return TypeContainsTypeParameter(pointer.PointedAtType);
    if (type is IArrayTypeSymbol array) return TypeContainsTypeParameter(array.ElementType);
    if (type is IFunctionPointerTypeSymbol functionPointer)
    {
      return TypeContainsTypeParameter(functionPointer.Signature.ReturnType) ||
        functionPointer.Signature.Parameters.Any(static parameter => TypeContainsTypeParameter(parameter.Type));
    }
    return type is INamedTypeSymbol namedType &&
      namedType.TypeArguments.Any(TypeContainsTypeParameter);
  }

  private static void EmitLazy(StringBuilder sb, MethodData[] methods, NativeImportAttribute nativeImportAttr, string innerImplName, bool updatedMemorySafetyRules)
  {
    // Fields - only for included methods
    foreach (var data in methods.Where(static m => m.ShouldInclude))
    {
      sb.AppendLine($"private static readonly global::System.Threading.Lock __lock_{data.Name} = new();"); // .NET 9
      sb.AppendLine($"private static nint __addr_{data.Name};"); // C# 9 (enhanced IntPtr)
      sb.AppendLine($"private static bool __resolved_{data.Name};"); // TODO/CONS: Maybe remove this and do a null check against addr field
      sb.AppendLine($"private static {data.FunctionPointerType} __fp_{data.Name};");
      sb.AppendLine();
    }

    // Ensure methods - only for included methods
    foreach (var data in methods.Where(static m => m.ShouldInclude))
    {
      sb.AppendLine($"private static void __Ensure_{data.Name}()");
      sb.AppendLine("{");
      sb.AppendLine($"    if (__resolved_{data.Name}) return;");
      sb.AppendLine($"    __lock_{data.Name}.Enter();");
      sb.AppendLine("    try");
      sb.AppendLine("    {");
      sb.AppendLine($"        if (__resolved_{data.Name}) return;");
      sb.AppendLine($"        if (!global::System.Runtime.InteropServices.NativeLibrary.TryGetExport(__lib, {data.EntryPoint.Literal}, out __addr_{data.Name}))");
      sb.AppendLine("        {");
      sb.AppendLine("            ThrowEntryPointNotFoundException();");
      sb.AppendLine("        }");
      EmitFunctionPointerCast(sb, data, updatedMemorySafetyRules, "        ");
      sb.AppendLine($"        __resolved_{data.Name} = true;");
      sb.AppendLine("    }");
      sb.AppendLine("    finally"); // Ensure the Lock is freed even if exception is thrown
      sb.AppendLine("    {");
      sb.AppendLine($"        __lock_{data.Name}.Exit();");
      sb.AppendLine("    }");
      sb.AppendLine("    return;");
      sb.AppendLine("    [global::System.Runtime.CompilerServices.MethodImplAttribute(global::System.Runtime.CompilerServices.MethodImplOptions.NoInlining), global::System.Diagnostics.CodeAnalysis.DoesNotReturnAttribute]");
      sb.AppendLine("    static void ThrowEntryPointNotFoundException() =>");
      sb.AppendLine($"        throw new global::System.EntryPointNotFoundException({data.EntryPoint.Literal});");
      sb.AppendLine("}");
      sb.AppendLine();
    }
  }

  private static void EmitEager(StringBuilder sb, MethodData[] methods, NativeImportAttribute nativeImportAttr, string innerImplName, bool updatedMemorySafetyRules)
  {
    // Function pointer fields - only for included methods
    foreach (var data in methods.Where(static m => m.ShouldInclude))
    {
      sb.AppendLine($"private static readonly {data.FunctionPointerType} __fp_{data.Name};"); // C# 9 (function pointer)
    }

    sb.AppendLine();
    sb.AppendLine($"static {innerImplName}()");
    sb.AppendLine("{");
    sb.AppendLine($"    if (!global::System.Runtime.InteropServices.NativeLibrary.TryLoad({nativeImportAttr.LibraryName.Literal}, out __lib)) {{ throw new global::System.DllNotFoundException({nativeImportAttr.LibraryName.Literal}); }}");

    // Initialize function pointers - only for included methods
    foreach (var data in methods.Where(static m => m.ShouldInclude))
    {
      sb.AppendLine("    {");
      sb.AppendLine($"        if (!global::System.Runtime.InteropServices.NativeLibrary.TryGetExport(__lib, {data.EntryPoint.Literal}, out var __addr_{data.Name}))");
      sb.AppendLine("        {");
      sb.AppendLine("            ThrowEntryPointNotFoundException();");
      sb.AppendLine("            [global::System.Runtime.CompilerServices.MethodImplAttribute(global::System.Runtime.CompilerServices.MethodImplOptions.NoInlining), global::System.Diagnostics.CodeAnalysis.DoesNotReturnAttribute]");
      sb.AppendLine("            static void ThrowEntryPointNotFoundException() =>");
      sb.AppendLine($"                throw new global::System.EntryPointNotFoundException({data.EntryPoint.Literal});");
      sb.AppendLine("        }");
      EmitFunctionPointerCast(sb, data, updatedMemorySafetyRules, "        ");
      sb.AppendLine("    }");
    }

    sb.AppendLine("}"); // Close static constructor
    sb.AppendLine();
  }

  private sealed class MethodData
  {
    public MethodData(
      IMethodSymbol Method,
      NativeImportMethodAttribute Attribute,
      string Name,
      string EntryPoint,
      CallingConvention CallingConvention,
      bool SuppressGCTransition,
      bool EnforceBlittable,
      bool ShouldInclude)
    {
      this.Method = Method;
      this.Attribute = Attribute;
      this.Name = Name;
      this.EntryPoint = EntryPoint;
      this.CallingConvention = CallingConvention;
      this.SuppressGCTransition = SuppressGCTransition;
      this.EnforceBlittable = EnforceBlittable;
      this.ShouldInclude = ShouldInclude;
      FunctionPointerType = ResolveFunctionPointerType(this);
    }

    public IMethodSymbol Method { get; }

    /// <summary>unmodified method's reconstructed attribute data</summary>
    public NativeImportMethodAttribute Attribute { get; }

    /// <summary>unique name (for field name)</summary>
    public string Name { get; }

    /// <summary>final effective entry point after resolving attributes</summary>
    public string EntryPoint { get; }

    /// <summary>final effective calling convention after resolving attributes</summary>
    public CallingConvention CallingConvention { get; }

    /// <summary>final effective suppress GC transition after resolving attributes</summary>
    public bool SuppressGCTransition { get; }

    /// <summary>final effective enforce blittable after resolving attributes</summary>
    public bool EnforceBlittable { get; }

    /// <summary>whether this method should be included in native imports (false = generate throw null stub)</summary>
    public bool ShouldInclude { get; }

    /// <summary>final computed function-pointer type</summary>
    public string FunctionPointerType { get; }

    public void Deconstruct(
      out IMethodSymbol Method,
      out NativeImportMethodAttribute Attribute,
      out string Name,
      out string EntryPoint,
      out CallingConvention CallingConvention,
      out bool SuppressGCTransition,
      out bool EnforceBlittable,
      out bool ShouldInclude,
      out string FunctionPointerType)
    {
      Method = this.Method;
      Attribute = this.Attribute;
      Name = this.Name;
      EntryPoint = this.EntryPoint;
      CallingConvention = this.CallingConvention;
      SuppressGCTransition = this.SuppressGCTransition;
      EnforceBlittable = this.EnforceBlittable;
      ShouldInclude = this.ShouldInclude;
      FunctionPointerType = this.FunctionPointerType;
    }
  }

  // nint -> function pointer conversion is an unsafe operation; under updated memory
  // safety rules it needs an explicit unsafe block since the impl class is no longer unsafe.
  private static void EmitFunctionPointerCast(StringBuilder sb, MethodData data, bool updatedMemorySafetyRules, string indent)
  {
    if (updatedMemorySafetyRules)
    {
      sb.AppendLine($"{indent}unsafe");
      sb.AppendLine($"{indent}{{");
      sb.AppendLine($"{indent}    __fp_{data.Name} = ({data.FunctionPointerType})__addr_{data.Name};");
      sb.AppendLine($"{indent}}}");
    }
    else
    {
      sb.AppendLine($"{indent}__fp_{data.Name} = ({data.FunctionPointerType})__addr_{data.Name};");
    }
  }

  private static string ResolveFunctionPointerType(MethodData data)
  {
    var suppressGCTransition = data.SuppressGCTransition;
    var ccString = data.CallingConvention switch
    {
      CallingConvention.Cdecl => suppressGCTransition ? "[Cdecl, SuppressGCTransition]" : "[Cdecl]",
      CallingConvention.StdCall => suppressGCTransition ? "[Stdcall, SuppressGCTransition]" : "[Stdcall]",
      CallingConvention.ThisCall => suppressGCTransition ? "[Thiscall, SuppressGCTransition]" : "[Thiscall]",
      CallingConvention.FastCall => suppressGCTransition ? "[Fastcall, SuppressGCTransition]" : "[Fastcall]",
      _ => suppressGCTransition ? "[SuppressGCTransition]" : "" // Fallback to platform-default
    };

    var args = string.Join(", ", data.Method.Parameters.Select(static p => p.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)));
    if (args.Length > 0) args += ", ";

    return $"delegate* unmanaged{ccString}<{args}{data.Method.ReturnType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}>"; // C# 9 (function pointer)
  }

  private static bool IsBlittable(ITypeSymbol t)
  {
    // TODO/CONS: Maybe remove this, or return true and let compiler/runtime handle it (crash in worst case)
    //return true;

    if (t is null)
    {
      return false;
    }
    if (t is IPointerTypeSymbol or IFunctionPointerTypeSymbol || t.TypeKind == TypeKind.Enum)
    {
      return true;
    }
    return t.SpecialType switch
    {
      SpecialType.System_Void => true,
      SpecialType.System_SByte => true,
      SpecialType.System_Byte => true,
      SpecialType.System_Int16 => true,
      SpecialType.System_UInt16 => true,
      SpecialType.System_Int32 => true,
      SpecialType.System_UInt32 => true,
      SpecialType.System_Int64 => true,
      SpecialType.System_UInt64 => true,
      SpecialType.System_IntPtr => true,
      SpecialType.System_UIntPtr => true,
      SpecialType.System_Single => true,
      SpecialType.System_Double => true,
      // NOTE: bool/char are special, whether they are blittable depends on the context...
      SpecialType.System_Boolean => true,
      SpecialType.System_Char => true,
      // Use best approximation of "blittable" that matches the language's unmanaged rules;
      // General language rule for unmanaged types includes primitives, structs with only unmanaged fields, etc.
      _ => t.IsUnmanagedType
    };
  }

  private static bool IsPartial(INamedTypeSymbol type)
    => type.DeclaringSyntaxReferences
      .Select(static r => r.GetSyntax())
      .OfType<TypeDeclarationSyntax>()
      .Any(static t => t.Modifiers.Any(static m => m.IsKind(SyntaxKind.PartialKeyword)));

  private static string GetTypeKind(INamedTypeSymbol symbol) =>
    // Proper Roslyn way (helper for determining class/struct/interface/record)
    symbol switch
    {
      { IsRecord: true, IsValueType: true } => "record struct",
      { IsRecord: true, IsValueType: false } => "record",
      { IsValueType: true } => "struct",
      { TypeKind: TypeKind.Interface } => "interface",
      _ => "class"
    };

  private static string GetAccessibilityString(ISymbol symbol) =>
    symbol.DeclaredAccessibility switch
    {
      Accessibility.Public => "public ",
      Accessibility.Private => "private ",
      Accessibility.Internal => "internal ",
      Accessibility.Protected => "protected ",
      Accessibility.ProtectedOrInternal => "protected internal ",
      Accessibility.ProtectedAndInternal => "private protected ",
      _ => ""
    };

  private static string EscapeParameterName(IParameterSymbol parameter)
  {
    // https://github.com/Cheatoid/NativeInvoke/issues/1
    // Try to get the raw parameter name from source to preserve @ prefix if it exists
    var rawName = GetRawParameterName(parameter);
    if (!string.IsNullOrEmpty(rawName))
    {
      // If we have the raw name with @ prefix, use it directly
      return rawName;
    }

    // Fallback: Use the symbol name and escape if it's a keyword
    var name = parameter.Name;
    return ShouldEscapeIdentifier(name) ? $"@{name}" : name;
  }

  private static string EscapeIdentifier(string identifier)
    => ShouldEscapeIdentifier(identifier) ? $"@{identifier}" : identifier;

  private static string GetRawParameterName(IParameterSymbol parameter)
  {
    // Try to get the syntax reference for this parameter
    var syntaxReferences = parameter.DeclaringSyntaxReferences;
    if (syntaxReferences.Length == 0) return string.Empty;

    var syntax = syntaxReferences[0].GetSyntax();
    if (syntax is ParameterSyntax parameterSyntax)
    {
      // Get the identifier text which preserves the @ prefix
      return parameterSyntax.Identifier.Text;
    }

    return string.Empty;
  }

  private static bool ShouldEscapeIdentifier(string identifier)
  {
    // Use Roslyn's SyntaxFacts to check if it's a keyword
    if (SyntaxFacts.GetKeywordKind(identifier) != SyntaxKind.None)
    {
      return true;
    }

    // Check for contextual keywords that need escaping in certain contexts
    // These are keywords that are only reserved in specific contexts
    return ContextualKeywordsThatNeedEscaping.Contains(identifier);
  }

  private static string GetFriendlyTypeName(Type type)
  {
    // Nullable`1 -> T?
    if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Nullable<>))
    {
      var underlyingType = type.GetGenericArguments()[0];
      return $"{underlyingType.Name}?";
    }
    return type.Name;
  }

  private static T? SafeGetNamedArgument<T>(AttributeData? attribute, string parameterName, SourceProductionContext context, Location location, T? defaultValue = default)
  {
    // Safe type casting with validation
    if (attribute?.NamedArguments == null) return defaultValue;

    var namedArg = attribute.NamedArguments.FirstOrDefault(kv => kv.Key == parameterName);
    if (namedArg.Key == null) return defaultValue;

    if (namedArg.Value.Value == null) return defaultValue;

    // Handle string
    if (typeof(T) == typeof(string) && namedArg.Value.Value is string stringValue)
    {
      return (T?)(object?)stringValue;
    }
    // Handle boolean
    if (typeof(T) == typeof(bool) && namedArg.Value.Value is bool boolValue)
    {
      return (T?)(object?)boolValue;
    }
    // Handle nullable boolean
    if (typeof(T) == typeof(bool?) && namedArg.Value.Value is bool boolValueNullable)
    {
      return (T?)(object?)boolValueNullable;
    }
    // Handle primitive types (int, uint, long, ulong, short, ushort, byte, sbyte, float, double, decimal)
    if (typeof(T).IsPrimitive && namedArg.Value.Value.GetType().IsPrimitive)
    {
      return (T?)(object?)namedArg.Value.Value;
    }
    // Handle nullable primitive types
    if (typeof(T).IsGenericType && typeof(T).GetGenericTypeDefinition() == typeof(Nullable<>) &&
        typeof(T).GetGenericArguments()[0].IsPrimitive && namedArg.Value.Value.GetType().IsPrimitive)
    {
      return (T?)(object?)namedArg.Value.Value;
    }
    // Handle enum types (including CallingConvention)
    if (typeof(T).IsEnum && namedArg.Value.Value.GetType().IsEnum)
    {
      return (T?)(object?)namedArg.Value.Value;
    }
    // Handle nullable enum types
    if (typeof(T).IsGenericType && typeof(T).GetGenericTypeDefinition() == typeof(Nullable<>) &&
        typeof(T).GetGenericArguments()[0].IsEnum && namedArg.Value.Value.GetType().IsEnum)
    {
      return (T?)(object?)namedArg.Value.Value;
    }
    // Handle enum from integer conversion
    if (typeof(T).IsEnum && namedArg.Value.Value is int enumIntValue && Enum.IsDefined(typeof(T), enumIntValue))
    {
      return (T?)Enum.ToObject(typeof(T), enumIntValue);
    }
    // Handle nullable enum from integer conversion
    if (typeof(T).IsGenericType && typeof(T).GetGenericTypeDefinition() == typeof(Nullable<>) &&
        typeof(T).GetGenericArguments()[0].IsEnum && namedArg.Value.Value is int enumIntValueNullable &&
        Enum.IsDefined(typeof(T).GetGenericArguments()[0], enumIntValueNullable))
    {
      var enumType = typeof(T).GetGenericArguments()[0];
      var enumValue = Enum.ToObject(enumType, enumIntValueNullable);
      return (T?)(object?)enumValue;
    }

    // Report warning for invalid type
    var expectedTypeName = GetFriendlyTypeName(typeof(T));
    context.ReportDiagnostic(Diagnostic.Create(
      Diagnostics.InvalidAttributeArgument,
      location,
      parameterName,
      expectedTypeName));

    return defaultValue;
  }
}

internal static partial class Extensions
{
  // C# 14 extension blocks are awesome
  extension(string @this)
  {
    public string Literal => SymbolDisplay.FormatLiteral(@this, true);
  }
}
