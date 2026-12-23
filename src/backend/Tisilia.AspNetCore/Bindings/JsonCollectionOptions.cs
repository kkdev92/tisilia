namespace Tisilia.AspNetCore.Bindings;

/// <summary>What the contract says about the items of the arrays, collections and dictionaries in JSON.</summary>
public sealed class JsonCollectionOptions
{
    /// <summary>
    /// Takes the items of collections and the values of dictionaries as the C# annotations write them: an item of
    /// <c>List&lt;string&gt;</c> is never null, one of <c>List&lt;string?&gt;</c> may be. By default every item of a reference type may be
    /// null, because System.Text.Json reads and writes a null item whatever the annotation says and has no option that refuses one. The
    /// server stays as it is: the application gives its word that it writes no null where its code has no <c>?</c>, and the client
    /// reports a response that breaks it as <c>codec-failure</c>, with the place of the null.
    /// </summary>
    public bool RespectNullableAnnotations { get; set; }
}
