using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace RoslynMcp;

/// <summary>
///     Shared symbol formatting utilities. Used by FileOutlineTool, GetSymbolDefinitionTool,
///     TypeMembersTool, ListTypesTool, and others for consistent signature rendering.
/// </summary>
internal static class SymbolFormatter
{
private static readonly SymbolDisplayFormat FullMethodSignatureFormat = new(
memberOptions:
SymbolDisplayMemberOptions.IncludeAccessibility |
SymbolDisplayMemberOptions.IncludeModifiers |
SymbolDisplayMemberOptions.IncludeType |
SymbolDisplayMemberOptions.IncludeParameters |
SymbolDisplayMemberOptions.IncludeRef,
parameterOptions:
SymbolDisplayParameterOptions.IncludeType |
SymbolDisplayParameterOptions.IncludeName |
SymbolDisplayParameterOptions.IncludeParamsRefOut |
SymbolDisplayParameterOptions.IncludeDefaultValue |
SymbolDisplayParameterOptions.IncludeExtensionThis,
genericsOptions:
SymbolDisplayGenericsOptions.IncludeTypeParameters,
miscellaneousOptions:
SymbolDisplayMiscellaneousOptions.UseSpecialTypes |
SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier
);

public static string FormatSignature(ISymbol symbol) => symbol switch {

IMethodSymbol m    => FormatMethod(m),
IPropertySymbol p  => FormatProperty(p),
IFieldSymbol f     => FormatField(f),
IEventSymbol e     => FormatEvent(e),
INamedTypeSymbol t => FormatType(t),
_                  => symbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)
};

public static string FormatMethod(IMethodSymbol method)
{
var returnType = method.ReturnsVoid
? "void"
: method.ReturnType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)
;

var parameters = string.Join(", ", method.Parameters.Select(p =>
$"{p.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)} {p.Name}"
));

var modifiers = FormatModifiers(method);

// A constructor, a finalizer, an operator and a conversion have metadata names (.ctor,
// op_Addition) that are no C# an agent can read or write; they are given as declared (#624).
return method.MethodKind switch {

MethodKind.Constructor         => $"{modifiers}{Escaped(method.ContainingType.Name)}({parameters})",
MethodKind.StaticConstructor   => $"static {Escaped(method.ContainingType.Name)}()",
MethodKind.Destructor          => $"~{Escaped(method.ContainingType.Name)}()",
MethodKind.Conversion          => $"{modifiers}{Conversion(method)} operator {Checked(method)}{returnType}({parameters})",
MethodKind.UserDefinedOperator => $"{modifiers}{returnType} operator {OperatorToken(method)}({parameters})",

// An operator of a static abstract interface member, implemented explicitly: 'static T I<T>.operator +(T a, T b)'.
// An explicit implementation takes no access modifier.
MethodKind.ExplicitInterfaceImplementation when method.ExplicitInterfaceImplementations is [{ MethodKind: MethodKind.UserDefinedOperator or MethodKind.Conversion } implemented]
=> implemented.MethodKind == MethodKind.UserDefinedOperator
? $"static {returnType} {Owner(implemented)}.operator {OperatorToken(implemented)}({parameters})"
: $"static {Conversion(implemented)} {Owner(implemented)}.operator {Checked(implemented)}{returnType}({parameters})",

_                              => $"{modifiers}{returnType} {Escaped(method.Name)}({parameters})"
};

static string Owner(IMethodSymbol member) => member.ContainingType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);

static string Checked(IMethodSymbol member) => SyntaxFacts.IsCheckedOperator(member.MetadataName) ? "checked " : "";

static string Conversion(IMethodSymbol member) => member.MetadataName.EndsWith("Implicit", StringComparison.Ordinal) ? "implicit" : "explicit";
}

/// <summary>
///     The token of a user-defined operator, from its metadata name (op_Addition: +), with
///     <c>checked</c> before it for a checked operator; the metadata name where C# has no token for it.
/// </summary>
private static string OperatorToken(IMethodSymbol method)
{
var token = SyntaxFacts.GetText(SyntaxFacts.GetOperatorKind(method.MetadataName));

if(token.Length == 0)
return method.Name;

return SyntaxFacts.IsCheckedOperator(method.MetadataName) ? $"checked {token}" : token;
}

/// <summary>
///     A name as C# writes it: a reserved keyword takes '@' (<c>class @event</c>), or a signature with
///     it is no C# (<c>public event()</c>). The metadata name of an indexer (<c>this[]</c>) and an
///     explicit implementation's dotted name are no keyword and stay as they are.
/// </summary>
private static string Escaped(string name)
=> SyntaxFacts.GetKeywordKind(name) == SyntaxKind.None ? name : $"@{name}";

public static string FormatFullMethodSignature(IMethodSymbol method)
	=> method.ToDisplayString(FullMethodSignatureFormat);

public static string FormatProperty(IPropertySymbol property)
{
var type      = property.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
var modifiers = FormatModifiers(property);
var accessors = new List<string>();

if(property.GetMethod is not null)
accessors.Add("get");
if(property.SetMethod is not null)
accessors.Add(property.SetMethod.IsInitOnly ? "init" : "set");

var accessorStr = accessors.Count > 0 ? $" {{ {string.Join("; ", accessors)}; }}" : string.Empty;

return $"{modifiers}{type} {Escaped(property.Name)}{accessorStr}";
}

public static string FormatField(IFieldSymbol field)
{
var type      = field.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
var modifiers = FormatModifiers(field);

return $"{modifiers}{type} {Escaped(field.Name)}";
}

public static string FormatEvent(IEventSymbol evt)
{
var type      = evt.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
var modifiers = FormatModifiers(evt);

return $"{modifiers}event {type} {Escaped(evt.Name)}";
}

public static string FormatType(INamedTypeSymbol type)
{
var kind      = type.TypeKind.ToString().ToLowerInvariant();
var modifiers = FormatModifiers(type);
var name      = type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);

return $"{modifiers}{kind} {name}";
}

public static string FormatModifiers(ISymbol symbol)
{
var parts = new List<string>();

if(symbol.IsStatic)
parts.Add("static");

// An instance member of an interface is abstract without saying so; a static one says it, since
// 'static' alone in an interface declares a member with a body.
if(symbol.IsAbstract && (symbol.ContainingType?.TypeKind != TypeKind.Interface || symbol.IsStatic))
parts.Add("abstract");

if(symbol.IsVirtual)
parts.Add("virtual");

if(symbol.IsOverride)
parts.Add("override");

if(symbol.IsSealed && symbol.Kind != SymbolKind.NamedType)
parts.Add("sealed");

var access = symbol.DeclaredAccessibility switch {

Accessibility.Public               => "public",
Accessibility.Private              => "private",
Accessibility.Protected            => "protected",
Accessibility.Internal             => "internal",
Accessibility.ProtectedOrInternal  => "protected internal",
Accessibility.ProtectedAndInternal => "private protected",
_                                  => null
};

if(access is not null)
parts.Insert(0, access);

return parts.Count > 0 ? string.Join(" ", parts) + " " : string.Empty;
}

internal static string? ExtractDocSummary(string? xml)
{
if(string.IsNullOrWhiteSpace(xml))
return null;

try {

var doc     = System.Xml.Linq.XDocument.Parse(xml);
var summary = doc.Root?.Element("summary")?.Value.Trim();

return string.IsNullOrWhiteSpace(summary) ? null : summary;
}
catch(System.Xml.XmlException) {

// Malformed XML documentation — return null rather than failing the whole tool call.

return null;
}
}
}
