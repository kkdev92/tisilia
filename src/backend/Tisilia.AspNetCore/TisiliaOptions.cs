using Tisilia.AspNetCore.Bindings;

namespace Tisilia.AspNetCore;

public enum TisiliaSelection
{
    /// <summary>Only endpoints registered with <c>WithTisiliaOperation</c> / <c>[TisiliaOperation]</c> are exported.</summary>
    Explicit,
}

/// <summary>Registration options. Registration never changes JSON, authentication or CORS settings.</summary>
public sealed class TisiliaOptions
{
    /// <summary>Stable API identifier used as <c>contract.apiId</c>.</summary>
    public string ApiId { get; set; } = "";

    public TisiliaSelection Selection { get; set; } = TisiliaSelection.Explicit;

    /// <summary>Route of the contract endpoint mapped by <c>MapTisiliaContract</c>.</summary>
    public string ContractRoute { get; set; } = "/__tisilia/contract";

    /// <summary>Route prefix of the Explorer assets mapped by <c>MapTisiliaExplorer</c>.</summary>
    public string ExplorerRoute { get; set; } = "/__tisilia";

    /// <summary>Outside Development the contract/Explorer endpoints require both this flag and <see cref="AuthorizationPolicy"/>.</summary>
    public bool AllowProduction { get; set; }

    /// <summary>Authorization policy name applied to the contract and Explorer endpoints. Required outside Development.</summary>
    public string? AuthorizationPolicy { get; set; }

    /// <summary>Explicit codec bindings for custom converters. Unknown converters are export errors, never <c>any</c>.</summary>
    public CodecBindingCollection Codecs { get; } = new();

    /// <summary>Explicit behavior registrations for Populate / initializer / callback effects. An unregistered effect is an export error.</summary>
    public BehaviorBindingCollection Behaviors { get; } = new();

    /// <summary>Resolver bindings: custom <c>IJsonTypeInfoResolver</c>s and contract modifiers of a profile's resolver chain.</summary>
    public ResolverBindingCollection Resolvers { get; } = new();

    /// <summary>
    /// The declared wire of <see cref="DateTime"/> values: System.Text.Json writes a DateTime according to its runtime
    /// Kind. Undeclared JSON uses the mixed-Kind union; declarations can narrow a default or individual member.
    /// HTTP offset inputs bind as UTC; fixed Local declarations are unsupported for parameters.
    /// </summary>
    public DateTimeBindingCollection DateTimes { get; } = new();

    /// <summary>
    /// What the client holds for enum values: the integer values (the default), or the names the server writes, for an enum whose
    /// converter reads and writes by name alone. Never changes how the server reads or writes an enum.
    /// </summary>
    public EnumDomainCollection Enums { get; } = new();

    /// <summary>
    /// Whether the items of JSON collections may be null: every item of a reference type (the default), or those the nullable
    /// annotations of the C# code say. Never changes what the server reads or writes.
    /// </summary>
    public JsonCollectionOptions Collections { get; } = new();

    /// <summary>
    /// Generic structs that hold whether an object member was sent (<c>Optional&lt;T&gt;</c>), so that a request can leave a member out,
    /// send null or send a value. A member of a declared wrapper type is the wrapper's value in the contract, and optional.
    /// </summary>
    public PresenceWrapperCollection PresenceWrappers { get; } = new();

    /// <summary>
    /// What a type's <c>BindAsync</c> or an MVC model binder reads from the request. A parameter bound by such code is exported only
    /// as declared; an undeclared one is an export error.
    /// </summary>
    public CustomBindingCollection CustomBinding { get; } = new();

    /// <summary>Documentation entries copied to <c>contract.documentation</c> (excluded from the semantic hash).</summary>
    public Dictionary<string, (string Summary, string Description)> Documentation { get; } = new(StringComparer.Ordinal);

    /// <summary>Name of the response header carrying the semantic hash when <see cref="EmitSemanticHashHeader"/> is enabled (opt-in).</summary>
    public string SemanticHashHeader { get; set; } = "x-tisilia-contract";

    /// <summary>
    /// Sends the semantic hash of the default export with every response of an operation, for the contract guard of the clients. It is
    /// computed once, when the application has started, and reads no module file; <see cref="ExportedContracts"/> spares the
    /// application the computation. When the contract cannot be exported, as in an application published trimmed or with Native AOT, the
    /// responses carry no header and the log says why.
    /// </summary>
    public bool EmitSemanticHashHeader { get; set; }

    /// <summary>
    /// The contracts that <c>tisilia export</c> wrote, of which the application sends the hashes instead of computing them. A path is
    /// relative to the content root. Name the contract of the default export, or of each group whose hash is sent, as exported from this
    /// version of the application: in Development the application still computes the hashes, in the background, and reports a file that
    /// has another; elsewhere it reports only operations that differ. An API without a file here has its hash computed, and the log says so.
    /// </summary>
    public List<string> ExportedContracts { get; } = [];

    /// <summary>Maps ApiExplorer group names to distinct API ids. When configured, every selected operation must belong to one group.</summary>
    public Dictionary<string, string> ContractGroups { get; } = new(StringComparer.Ordinal);

    /// <summary>Limit the default export to this group, for example when exporting or running conformance for one client.</summary>
    public string? ContractGroup { get; set; }

    /// <summary>Optional response header for the hash of each operation's group, independent of the default export header.</summary>
    public string? GroupSemanticHashHeader { get; set; }
}
