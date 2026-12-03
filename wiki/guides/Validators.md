A [collection definition](./Managing-Collections.md) can declare a
[`$jsonSchema` validator](https://www.mongodb.com/docs/manual/core/schema-validation/): the schema itself, without the
`$jsonSchema` wrapper. In C# it's a JSON string or a `BsonDocument`; in JavaScript, an object.

## Example

**C#**

```csharp
[ManagedCollection("customers")]
public sealed class Customers : ICollectionDefinition<BsonDocument>
{
    public void Define(CollectionBuilder<BsonDocument> collection) =>
        collection.Validator.JsonSchema("""
            {
              "bsonType": "object",
              "required": ["email", "tier"],
              "properties": {
                "email": { "bsonType": "string" },
                "tier":  { "enum": ["Standard", "Gold", "Platinum"] }
              }
            }
            """)
            .Level(ValidationLevel.Moderate)
            .Action(ValidationAction.Warn);
}
```

**JavaScript**

```js
export const customers = collection('customers', c => {
  c.validator
    .jsonSchema({
      bsonType: 'object',
      required: ['email', 'tier'],
      properties: {
        email: { bsonType: 'string' },
        tier: { enum: ['Standard', 'Gold', 'Platinum'] },
      },
    })
    .level('moderate')
    .action('warn');
});
```

## Level and action

| `ValidationLevel` | JavaScript | Checks |
|---|---|---|
| `Strict` (MongoDB's default) | `'strict'` | Every insert and update. |
| `Moderate` | `'moderate'` | Inserts, and updates to documents that are already valid. |
| `Constraint` (9.0+) | `'constraint'` | Every insert and update, and guarantees every document is valid. |
| `Off` | `'off'` | Nothing. |

| `ValidationAction` | JavaScript | On a failing write |
|---|---|---|
| `Error` (MongoDB's default) | `'error'` | Rejects it. |
| `Warn` | `'warn'` | Allows it and logs the failure to the `mongod` log. |
| `ErrorAndLog` (8.1+) | `'errorAndLog'` | Rejects it and logs it. |

Not declaring `Level` or `Action` leaves the server's setting alone.

## How it's applied

The schema is created with the collection and changed in place with `collMod`.

- Field names are written as stored, not rendered through class maps.
- MongoDB's `$jsonSchema` is draft 4 plus `bsonType`, without `$ref`, `$schema`, `default`, `definitions`, `format`,
  `id` or `type: integer`.

## Existing documents

MongoDB doesn't check existing documents when a validator changes, only later writes. So before adding or changing one,
`plan` and `up` count the documents it would reject and show a few `_id`s.

| [`validators.onInvalidDocuments`](../reference/Configuration.md#validators) | |
|---|---|
| `warn` (default) | It's applied anyway, with a warning. |
| `fail` | The run stops with exit code `4`. `--allow-invalid-documents customers` approves one collection. |

`validators.countInvalidDocuments: false` skips the count on very large collections.

### Rolling out a stricter rule

1. Deploy it with `ValidationAction.Warn` (`'warn'`).
2. Fix the data in a [migration](./Writing-Migrations.md).
3. Switch to `ValidationAction.Error` (`'error'`).

## Undeclared validators

A validator on the server that the definition doesn't declare is left alone and reported, unless
`validators.prune: remove`, which removes it and records it first.

## See also

- [Managing Collections](./Managing-Collections.md)
- [Configuration: validators](../reference/Configuration.md#validators)
