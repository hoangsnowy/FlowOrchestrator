# Expressions

Expressions let you reference the trigger payload and prior step outputs inside step inputs without writing any C# code. They are declared as string values in `StepMetadata.Inputs` and are resolved at execution time.

## Syntax

An expression starts with `@`. Non-expression strings are passed through as-is.

The whole value must be one expression. Text and expressions cannot be mixed: `"Order @triggerBody()?.orderId"` is a plain text.

### Where expressions are evaluated

An expression is evaluated when it is

- a value in `Inputs`,
- a value in a nested `Dictionary<string, object?>`,
- an item of an array or a list of texts or objects (`string[]`, `object[]`, `List<string>`, `List<object?>`).

Expressions in **other types stay plain text**. The two that people try are `Dictionary<string, string>` and anonymous objects:

```csharp
// Evaluated
["headers"] = new Dictionary<string, object?> { ["X-Order"] = "@triggerBody()?.orderId" },
["ids"]     = new[] { "@triggerBody()?.firstId", "@triggerBody()?.secondId" },

// NOT evaluated: the handler gets the text "@triggerBody()?.orderId"
["headers2"] = new Dictionary<string, string> { ["X-Order"] = "@triggerBody()?.orderId" },
["order"]    = new { Id = "@triggerBody()?.orderId" }
```

### Trigger expressions

| Expression | Resolves to |
|---|---|
| `@triggerBody()` | The full trigger body as a `JsonElement` |
| `@triggerBody()?.fieldName` | A top-level field from the trigger body |
| `@triggerBody().fieldName` | Same as `@triggerBody()?.fieldName` — the plain-dot form is accepted and is equally null-safe |
| `@triggerBody()?.nested.child` | A nested field (dot-notation path) |
| `@triggerBody()?.items[0].name` | An array element, then a field |
| `@triggerHeaders()` | All trigger headers as a `JsonElement` |
| `@triggerHeaders()['X-Request-Id']` | A specific header value |

### Step output expressions

Reference the output of a prior step directly in a downstream step's inputs:

| Expression | Resolves to |
|---|---|
| `@steps('key').output` | Full output of step `key` as a `JsonElement` |
| `@steps('key').output.field` | Top-level field from the output (null-safe) |
| `@steps('key').output.nested.child` | Nested field via dot notation |
| `@steps('key').output.items[0]` | Array element by zero-based index |
| `@steps('key').output.items[0].name` | Combined array + nested access |
| `@steps('key').status` | Step status as a string (`"Succeeded"`, `"Failed"`, etc.) |
| `@steps('key').error` | Why the step failed, or why it was skipped; `null` otherwise. When the handler threw an exception, this is the whole text of the exception with its stack trace |

Both single and double quotes are accepted for the step key: `@steps('key')` and `@steps("key")` are equivalent.

### Sibling references inside a ForEach

When a `@steps('key')` expression is evaluated from a step running **inside a ForEach
loop**, a bare (dot-free) key that is not a top-level step is resolved against the
current iteration's scope. A child running as `process_orders.2.archive_order` reads
`@steps('validate_order').output.note` from `process_orders.2.validate_order` — its own
iteration, not iteration 0:

```csharp
["message"] = "@steps('validate_order').output.note"
```

A bare key that *is* a top-level step (e.g. `@steps('prepare_batch')`) is left unchanged,
so upstream references from inside a loop still work. To read a specific iteration from
outside its scope, write the fully-qualified runtime key: `@steps('process_orders.0.validate_order')`.
See [ForEach Loops → Referencing a Sibling Step's Output](foreach.md) for the full rules.

## Null-Safe Access

The `?.` operator means: if any segment in the path is `null` or missing, the whole expression evaluates to `null` rather than throwing. This matches the C# null-conditional operator semantics.

```csharp
["orderId"] = "@triggerBody()?.orderId"
// → null if body is empty or orderId is missing
// → "ORD-123" if body is { "orderId": "ORD-123" }
```

## Nested Paths

Dot notation traverses nested objects:

```csharp
// Trigger body: { "order": { "customer": { "email": "alice@example.com" } } }
["email"] = "@triggerBody()?.order.customer.email"
// → "alice@example.com"
```

## Array Element Access

Bracket notation accesses array items by zero-based index:

```csharp
// Trigger body: { "items": [{ "sku": "SKU-001" }, { "sku": "SKU-002" }] }
["firstSku"] = "@triggerBody()?.items[0].sku"
// → "SKU-001"
```

## Header Access

```csharp
// Trigger headers include: X-Correlation-Id: abc-123
["correlationId"] = "@triggerHeaders()['X-Correlation-Id']"
// → "abc-123"
```

## Literal Values

Any value that does **not** start with `@` is treated as a literal and passed through unchanged:

```csharp
["status"]   = "pending",               // literal string
["maxItems"] = 10,                      // literal int (int, not string)
["enabled"]  = true,                    // literal bool
["message"]  = "@triggerBody()?.note"   // expression
```

> [!WARNING]
> A text that starts with `@` but is no known expression is also passed through unchanged, without an error. Look for a typing error when a handler receives the expression itself, for example `@triggerBdy()?.note` or `@steps('fetch').outputs.id` (it is `.output`).

Only text written in the flow manifest is ever evaluated. A value an expression **resolves to** is data:
if a trigger payload field, a header, or a prior step's output happens to contain a string such as
`@steps('charge').output.token` or `@triggerHeaders()['Authorization']`, the step receives that string
verbatim. Each input value is classified once, from the manifest's own text, and a substituted value is
never scanned again — including when a `Pending` step is re-polled with its already-resolved inputs.

## Security: Excluded Headers

The following headers are **never captured** from trigger requests, regardless of what is sent.

Sensitive auth/session headers:

- `Authorization`
- `Proxy-Authorization`
- `Cookie`
- `Set-Cookie`
- `X-Webhook-Key`

Low-level transport headers:

- `Connection`
- `Transfer-Encoding`
- `Upgrade`
- `Content-Length`

Only these headers are left out. **Any other header with a credential, such as `X-Api-Key` or `Ocp-Apim-Subscription-Key`, is stored with the run** as it is. Remove it at your gateway if no step needs it.

## Resolution Timing

Expressions are resolved immediately before `IStepHandler.ExecuteAsync` is called, not when the flow manifest is loaded. This guarantees that the full trigger payload is available even for steps that run minutes or hours after the initial trigger (e.g., after a polling delay).

## Practical Example

A webhook trigger delivers:

```json
{
  "batchId": "BATCH-001",
  "orderIds": ["ORD-001", "ORD-002", "ORD-003"],
  "metadata": { "priority": "high" }
}
```

Step manifest using expressions:

```csharp
Steps = new StepCollection
{
    ["log_batch"] = new StepMetadata
    {
        Type = "LogMessage",
        Inputs = new Dictionary<string, object?>
        {
            ["message"]  = "@triggerBody()?.batchId",    // "BATCH-001"
            ["priority"] = "@triggerBody()?.metadata.priority"  // "high"
        }
    },
    ["process_orders"] = new LoopStepMetadata
    {
        Type = "ForEach",
        ForEach = "@triggerBody()?.orderIds",  // iterates over ["ORD-001", "ORD-002", "ORD-003"]
        // ...
    }
}
```

## Receiving Expressions in Handlers

Give each input property the type that you need. FlowOrchestrator converts the resolved value to it, whether it comes from an expression or is a literal:

```csharp
public sealed class SubmitOrderInput
{
    public string? OrderId { get; set; }          // text
    public decimal Total { get; set; }            // number, or a text with a number
    public int? Priority { get; set; }            // null when the field is missing; a plain int would be 0
    public List<OrderLine>? Lines { get; set; }   // JSON array of objects
}

public sealed class OrderLine
{
    public string? Sku { get; set; }
    public int Quantity { get; set; }
}
```

- A value that cannot be converted, such as `"abc"` for a number, fails the step. The reason names the step and the input type.
- **Texts with numbers are read with the invariant culture:** the point is the decimal separator, and the comma is only a thousands separator. `"12.50"` becomes `12.5`, but `"12,50"` becomes `1250`. Send amounts as JSON numbers, or with a point.
- A JSON object or array becomes its JSON text when the property is a `string`.

Use `object?` when the type is not known in advance. The value is then a `JsonElement`, or a plain value such as `string` for a literal:

```csharp
// Call it with the property, for example TextOf(step.Inputs.Message).
private static string? TextOf(object? value) => value switch
{
    string s                                           => s,
    JsonElement { ValueKind: JsonValueKind.String } el => el.GetString(),
    JsonElement el                                     => el.GetRawText(),   // numbers, objects, arrays as JSON
    _                                                  => value?.ToString()
};
```

## Step Output Expressions in Practice

Step output expressions eliminate the need to inject `IOutputsRepository` into downstream handlers. The manifest declares the dependency, and the engine resolves the value before calling `ExecuteAsync`.

**Before** — handler manually fetches the prior step's output:

```csharp
public sealed class SubmitHandler : IStepHandler<SubmitInput>
{
    private readonly IOutputsRepository _outputs;

    public SubmitHandler(IOutputsRepository outputs) => _outputs = outputs;

    public async ValueTask<object?> ExecuteAsync(IExecutionContext ctx, IFlowDefinition flow, IStepInstance<SubmitInput> step)
    {
        var prev = await _outputs.GetStepOutputAsync(ctx.RunId, "fetch_orders");
        var orderId = ((JsonElement)prev!).GetProperty("orderId").GetString();
        // use orderId...
        return new { Submitted = orderId };
    }
}
```

**After** — manifest wires the data, handler stays clean:

```csharp
["submit_to_wms"] = new StepMetadata
{
    Type = "SubmitToWms",
    RunAfter = new RunAfterCollection { ["fetch_orders"] = [StepStatus.Succeeded] },
    Inputs = new Dictionary<string, object?>
    {
        ["orderId"] = "@steps('fetch_orders').output.orderId"
    }
}
```

The handler needs no repository:

```csharp
public sealed class SubmitInput
{
    public string? OrderId { get; set; }
}

public sealed class SubmitHandler : IStepHandler<SubmitInput>
{
    public ValueTask<object?> ExecuteAsync(IExecutionContext ctx, IFlowDefinition flow, IStepInstance<SubmitInput> step)
    {
        var orderId = step.Inputs.OrderId;
        // use orderId...
        return ValueTask.FromResult<object?>(new { Submitted = orderId });
    }
}
```

### Null-safety behaviour

- Reference to a step that **exists in the manifest but has not yet run** → `null` (the `runAfter` graph guarantees ordering, so this only occurs with authoring mistakes).
- Reference to a step key **not in the manifest** → throws `FlowExpressionException` at resolution time, and the step fails.
- Field path that does not exist on the output object → `null`.

### Caching

Within a single step execution, all `@steps('key').*` expressions referencing the same step key share a single `IOutputsRepository.GetStepOutputAsync` call. Referencing `@steps('fetch').output.a` and `@steps('fetch').output.b` in the same `Inputs` dictionary costs one repository round-trip, not two.
