# Mapping

Gnissel maps rows to objects, and parameters to database values, with code that a Roslyn source generator
writes into your `[DbMappers]` class. There is no reflection at run time.

```csharp
[DbMappers]
public partial class Mappers;

var mappers = new Mappers(new SnakeCaseDbNameProvider());
```

## Which types get mappers

The generator looks at your code and creates mappers for

- the row types of `Query<T>`, `QuerySingle<T>` and `QuerySingleOrDefault<T>` calls, including the members
  of those types and the elements of tuples,
- the types of the values interpolated into SQL: passed to those methods and to `NonQuery`, or in a fragment
  (`Sql filter = $"age > {age}"`),
- types marked with `[DbMap]`, and types listed on the mappers class with `[DbMap(typeof(T))]`.

A type that is only used through a type parameter (`Get<T>() => db.Query<T>(...)`) cannot be found that way.
List it on the mappers class:

```csharp
[DbMappers]
[DbMap(typeof(User))]
public partial class Mappers;
```

If a mapper is missing at run time, the exception names the type and tells you to do this.

## How a row becomes an object

- The constructor with the most parameters is used. Remaining settable properties are set after construction.
- Each parameter or property is matched to a result column **by name**, through the name provider. Matching
  is case-sensitive; alias columns in SQL when names differ (`SELECT full_name AS name`).
- A member whose type is itself a class or record is read from the same row (see nested objects below).
- A nullable complex type is `null` when all of its columns are null, which is what a `LEFT JOIN` without a
  match produces: `Query<(User user, Device? device)>(...)`.
- In a tuple, the elements consume the columns in order, so `SELECT u.*, d.*` maps to `(User, Device)`.

## Names

| Name provider | `UserName` maps to |
| --- | --- |
| `SnakeCaseDbNameProvider` | `user_name` (acronyms are one word: `UserID` maps to `user_id`) |
| `DefaultDbNameProvider` | `UserName` |

Implement `IDbNameProvider` for other conventions. Override a single member with `[DbName]`:

```csharp
public record User(
    [property: DbName("user_id")] int Id,
    [DbName("full_name")] string Name
);
```

### Nested objects

Columns of a nested object are named after the leaf member by default (`User.Address.Street` → `street`).
Set `PrefixNestedColumns` to include the parent (`address_street`), or override `CombineColumnNames` in your
own name provider:

```csharp
var mappers = new Mappers(new SnakeCaseDbNameProvider { PrefixNestedColumns = true });
```

### Wrapper types

A type with exactly one member of a built-in type is treated as a wrapper of that value and maps to a single
column. It can be used as a row type, as a member and as a parameter:

```csharp
public record UserId(int Value);
public record User(UserId Id, string Name);

var user = await db.QuerySingle<User>($"SELECT * FROM users WHERE id = {new UserId(1)}");
```

## Enums

By default (`AsIs`) an enum is passed to the database driver unchanged. With Npgsql that requires a PostgreSQL
enum type mapped on the data source. To store enums as text or integers instead:

```csharp
[DbMappers(EnumMappingTechnique = MappingTechnique.AsString)]   // or AsInteger
public partial class Mappers;
```

or per enum: `[DbMap(Technique = MappingTechnique.AsString)] public enum Role { ... }`.

## Mapping a type to a single database value

The attribute works on classes, structs and enums. `AsIs` hands the whole object to the driver as one value, for example a JSON column:

```csharp
[DbMap(Technique = MappingTechnique.AsIs, DbTypeName = "jsonb")]
public record UserSettings(string Theme, int FontSize);
```

For a single parameter, the database type can also be given in the SQL: `{value:jsonb}`.

`MappingTechnique.Custom` generates no reader; you supply an `ObjectReader<T>` on the generated mappers class
yourself. This is the way to read abstract types or types that need parsing.

## Accessibility of mapped types

Mapped types can be `public` or `internal`. A `private` (or `protected`) nested type can only be mapped by a
`[DbMappers]` class declared inside the same class:

```csharp
public partial class UserRepository(DbContext db)
{
    private record NameRow(int Id, string Name);

    [DbMappers]
    private partial class Mappers;
}
```

If no mappers class can access a queried type, the build warns with `GNISSEL006`.

## Arrays and collections

A collection is one parameter or one column, an array in the database: `WHERE id = ANY({ids})`. The elements can
be built-in types, wrapper types (`UserId[]`), enums, and types with `AsIs` and a `DbTypeName` (`jsonb[]`).

- Parameters: arrays and the generic collection types (`List<T>`, `IEnumerable<T>`, `IReadOnlyList<T>`,
  `HashSet<T>`, `ImmutableArray<T>`, ...).
- Columns: arrays, `List<T>`, `IEnumerable<T>`, `ICollection<T>`, `IList<T>`, `IReadOnlyCollection<T>`,
  `IReadOnlyList<T>`, `HashSet<T>`, `ISet<T>`, `IReadOnlySet<T>`, `ImmutableArray<T>`, `ImmutableList<T>`,
  `ImmutableHashSet<T>`.

A collection of objects with several members is not an array of values. Send it as JSON (`{items:jsonb}`) or, in
PostgreSQL, as rows with `Sql.Unnest(items)`.

## Compiler diagnostics

The package contains the generator and an analyzer. They report mistakes when you build, with ids starting
with `GNISSEL`:

| Id | Severity | Meaning |
| --- | --- | --- |
| GNISSEL001 | Error | The `[DbMappers]` class (or a type containing it) is not `partial` |
| GNISSEL002 | Error | A mapped type contains itself, directly or indirectly. Query a flat row type instead |
| GNISSEL003 | Error | Two mapped types get the same mapper name. Rename one or use separate mappers classes |
| GNISSEL004 | Error | An abstract type is queried. Query a concrete type or use `MappingTechnique.Custom` |
| GNISSEL005 | Info | A query on a type parameter: register the concrete types with `[DbMap(typeof(T))]` |
| GNISSEL006 | Warning | A queried type is private and not accessible from any `[DbMappers]` class. Make it internal or public, or nest a mappers class in the same class |
| GNISSEL100 | Warning | A query or statement is created but never executed (usually a missing `await`) |
| GNISSEL101 | Warning | SQL text in a `string` is interpolated into SQL and becomes a parameter ([dynamic SQL](https://github.com/Cooke/gnissel/blob/main/docs/dynamic-sql.md#a-string-is-always-a-parameter)) |
| GNISSEL000 | Error | The generator failed. Please report it |
