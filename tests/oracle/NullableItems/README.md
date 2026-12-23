# NullableItems

A program behind `TisiliaOptions.Collections`. It shows that System.Text.Json reads and writes a null item of a
`List<string>` with `RespectNullableAnnotations` on, which refuses a null member. It shows where the C# compiler records
whether an item may be null: for a member, for the base type of a type, and for the return type of a method or a lambda. It
records nothing for an interface that a type implements itself, for code without annotations, and for a lambda that returns
the result of a generic method or a value of an anonymous type. And it shows that `NullabilityInfoContext` answers "nullable"
for the items of both a `List<T>` and a `List<T?>` in a `Page<string>`, and reads no base type. Export reads the attributes
itself for these reasons (`CollectionNullabilityTests`). It is a .NET 11 file-based app run from the repository root; the root
`Directory.Build.props` applies to it, so the file overrides what it needs with `#:property`.

```text
dotnet run tests/oracle/NullableItems/observe.cs
```

Nothing here is built by any project or shipped in a package.
