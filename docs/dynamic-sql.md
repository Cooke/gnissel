# Dynamic SQL

There is no query builder. A statement whose text depends on the input is composed from `Sql` values, which
keep their parameters:

```csharp
List<Sql> filters = [];
if (name is not null)
    filters.Add($"name = {name}");
if (minAge is not null)
    filters.Add($"age >= {minAge}");

var users = await db.Query<User>($"SELECT * FROM users WHERE {Sql.And(filters)} ORDER BY id").ToArrayAsync();
// SELECT * FROM users WHERE (name = $1) AND (age >= $2) ORDER BY id
```

| | |
| --- | --- |
| `Sql.And(conditions)` | Conditions in parentheses, combined with `AND`. `TRUE` when there are none |
| `Sql.Or(conditions)` | The same with `OR`. `FALSE` when there are none |
| `Sql.Join(", ", parts)` | Parts with a separator: assignments, columns, `ORDER BY`. Empty when there are none |
| `Sql.Empty` | Adds nothing |
| `Sql.Id(name)` | A quoted table or column name |
| `Sql.Inject(text)` | Raw text. Never use it with user input |

`And`, `Or` and `Join` skip null and empty parts, and take a list or the parts themselves. They nest:
`Sql.And($"active", Sql.Or($"a = {a}", $"b = {b}"))`.

**`Sql.And` without conditions matches every row.** That is right for a search and dangerous for a `DELETE` or
`UPDATE`: check that there is a condition first.

## Examples

```csharp
// A clause that is only there sometimes
$"SELECT * FROM users {(activeOnly ? $"WHERE active" : Sql.Empty)}"

// Update only what was given
List<Sql> assignments = [];
if (newName is not null)
    assignments.Add($"name = {newName}");
if (newAge is not null)
    assignments.Add($"age = {newAge}");
if (assignments.Count > 0)
    await db.NonQuery($"UPDATE users SET {Sql.Join(", ", assignments)} WHERE id = {id}");

// Sort order from the user: choose between texts written in the code
Sql order = sort switch
{
    "name" => $"name",
    "age" => $"age DESC",
    _ => $"id",
};
$"SELECT * FROM users ORDER BY {order}"
```

## A string is always a parameter

`$"..."` is a `string` unless something asks for `Sql`. A string interpolated into SQL becomes a parameter
value, so these are safe from injection but do not do what they say:

```csharp
var filter = $"name = {name}";                               // a string
$"SELECT * FROM users WHERE {filter}"                        // WHERE $1

$"SELECT * FROM users {(on ? $"WHERE active" : $"")}"        // both branches are strings: users $1
```

Declare the fragment as `Sql` (`Sql filter = $"..."`) and use `Sql.Empty` for the other branch. The analyzer
warns with `GNISSEL101` when a string that looks like SQL is used as a parameter.

## Prepared statements

A value never changes the text of a statement, but a condition that comes and goes does. To the database each
text is a statement of its own:

- `n` optional filters give up to 2ⁿ texts: 5 filters, 32 statements.
- A list with one parameter per value (`IN ($1, $2, ...)`) gives one text per length.
- A sort order or an identifier that varies multiplies them.

This matters when statements are prepared automatically (`Max Auto Prepare` in Npgsql,
[off by default](https://github.com/Cooke/gnissel/blob/main/docs/postgresql-performance.md#prepared-statements-opt-in)).
Every connection keeps a limited number of prepared statements. Each text that is repeated takes one of them, and
when they are used up it pushes out another statement, possibly one that runs all the time. The result is
correct but can be slower than without prepared statements. Statistics per statement (`pg_stat_statements`)
are split between the texts too.

If you do not use prepared statements, compose freely. If you do:

| Statement | What to do |
| --- | --- |
| A list of values | One array parameter, always: `id = ANY({ids})`. The same text for any number of values |
| Runs often, with a few optional filters | One fixed text (below) |
| Runs often, and a few combinations dominate | Write those as separate statements |
| A search with many filters that runs now and then | Compose it, and keep it from being prepared: raise `Auto Prepare Min Usages`, or run it on a context with its own `NpgsqlDataSource` with `Max Auto Prepare=0` |

Whenever you compose, add the conditions in a fixed order. `a AND b` and `b AND a` are different texts.

### One fixed text

A filter that can be turned off with its parameter keeps the text the same:

```csharp
$"""
SELECT * FROM users
WHERE ({name} IS NULL OR name = {name})
  AND ({minAge} IS NULL OR age >= {minAge})
"""
```

PostgreSQL normally plans such a statement again with the actual values on each execution, also when it is
prepared, and then uses an index as if the unused filters were not there. A *generic* plan has to work for
every value and cannot: with `plan_cache_mode = force_generic_plan` the same lookup by name scans the whole
table. Check with `EXPLAIN` if such a statement on a large table becomes slow after some executions; for that
one, compose the text instead.
