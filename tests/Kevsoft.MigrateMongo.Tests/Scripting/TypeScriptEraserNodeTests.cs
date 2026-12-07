using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using Kevsoft.MigrateMongo.Scripting;
using Shouldly;

namespace Kevsoft.MigrateMongo.Tests.Scripting;

/// <summary>
/// Compares <see cref="TypeScriptEraser"/> with Node.js's own type stripping (<c>module.stripTypeScriptTypes</c>, Node 22.15+ and 24+),
/// an independent implementation that also replaces types with spaces, so the outputs should match exactly, and both
/// should refuse the same TypeScript. Skipped when Node.js (with type stripping) isn't installed, except on CI (the
/// <c>CI</c> environment variable is set), which installs it: there a missing Node.js fails the tests.
/// </summary>
public sealed class TypeScriptEraserNodeTests
{
    private const string Script = """
        const { stripTypeScriptTypes } = require('node:module');
        let input = '';
        process.stdin.setEncoding('utf8');
        process.stdin.on('data', d => input += d);
        process.stdin.on('end', () => {
          // Older Node.js has no type stripping, or a stripper that differs from TypeScript's (22.14 and 23.x before
          // the stripper was updated): exit with an error so the test is skipped rather than failing.
          const [major, minor] = process.versions.node.split('.').map(Number);
          const supported = major === 22 ? minor >= 15 : major >= 24;
          if (!supported || typeof stripTypeScriptTypes !== 'function') process.exit(2);
          const results = JSON.parse(input).map(source => {
            try { return { output: stripTypeScriptTypes(source) }; } catch (e) { return { error: String(e.message) }; }
          });
          process.stdout.write(JSON.stringify(results));
        });
        """;

    /// <summary>TypeScript Node.js erases exactly as we do. (Where we deliberately differ is covered in TypeScriptEraserTests.)</summary>
    public static readonly string[] Corpus =
    [
        // Annotations
        "let x: number = 1;",
        "const a: string[] = [], b: Array<Map<string, number>> = [];",
        "let u: string | undefined, i: A & B, f: (a: number) => void;",
        "let x!: number;",
        "const { a, b }: { a: string; b: number } = o;",
        "const [a, b]: [string, number] = t;",
        "function f(a: number, b?: string, ...rest: unknown[]): void {}",
        "function f({ a, b }: Options = {}, [c]: number[] = []): Promise<void> { return p; }",
        "function f(this: Window, a: number) {}",
        "function f(this: Window) {}",
        "function f(this: Window,) {}",
        "function f(this) {}",
        "function f<T extends object = {}>(x: T): x is T & {} { return true; }",
        "function assert(v: unknown): asserts v is string {}",
        "function assert(v: unknown): asserts v {}",
        "try { } catch (e: unknown) { }",
        "for (let i: number = 0; i < 10; i++) {}",
        "for (const x of xs as number[]) {}",
        "async function* g<T>(): AsyncGenerator<T> { yield* other<T>(); }",
        // Arrows
        "const f = (a: number, b: string): boolean => a > 0;",
        "const f = async (a: number): Promise<void> => { await a; };",
        "const f = <T,>(x: T): T => x;",
        "const f = async <T,>(x: T) => x;",
        "const f = ({ a }: { a: number }): number => a;",
        "const f = (...args: any[]) => args;",
        "const f = (a?: number) => a;",
        "const f = (a): \n T => a;",
        "const f = (a)\n: number => a;",
        "if (count as number < 10) {}",
        "const ok = a as string > b && c as unknown < d;",
        "const f = (a,\n b: number): void =>\n a;",
        "a ? (b): c => d : e;",
        "a ? (b) : c => d;",
        "a ? (b): c => d : (e): f => g;",
        "const f = x => x as any;",
        "function f(){ return <T,\n U>(x: T) => x; }",
        "function f(){ return <T>\n(x: T) => x; }",
        "function f(){ return <T>(\nx: T) => x; }",
        "function f(){ throw <\nT>(x: T) => x; }",
        "function* g(){ yield <\nT>(x: T) => x; }",
        "const x = async <\nT>(x: T) => x;",
        // Generic arrow functions with untyped parameters, which could also be read as a cast of the parameter list
        "const f = <T>(x) => x;",
        "const f = <T>(x, y) => { return [x, y]; };",
        "const f = <T>() => 1;",
        "const x = async <T\n>(x: T) => x;",
        "const x = <\nT>(x: T) => x;",
        "const x = <\nT>(x: T): T => x;",
        "x = a ? <\nT>(x: T) => x : b;",
        "f(<\nT>(x: T) => x);",
        "function f(){ return <T,\n U>(x: T): \n T => x; }",
        "function f(){ return <T,>(x: T): \n T => x; }",
        "const f = async x => x;",
        "const f = async (x) => x;",
        "async(x);",
        // Casts and non-null
        "let a = b as unknown as T;",
        "let a = b as const;",
        "let a = b satisfies T;",
        "let a = b satisfies Record<string, () => void>;",
        "let a = b!;",
        "let a = b!.c!.d![0]!();",
        "let a = b as T\n(c)",
        "let a = b satisfies T\n[1]",
        "let a = b as T\n`c`",
        "let a = b as T\n+c",
        "let a = b!\n(c)",
        "let a = b as T;\n(c)",
        "let x = y as T\n.c",
        "if (a as boolean) {}",
        "x = (y as any).z;",
        "f(a as any, b satisfies B);",
        // Type arguments
        "f<T>(x); a?.b<T>(); new A<T>; new A<T>(); f<T>`x`;",
        "f?.<T>(x);",
        "const m = new Map<string, Array<number>>();",
        "const g = f<string>;",
        "a < b > c;",
        "a < b > (c);",
        "let v = a<b>\n[0];",
        "f<T>\n(x)",
        "for (let i = 0; i < n; i++) {}",
        "if (a < b && c > d) {}",
        "x = a < b ? c : d > e;",
        "x = a >> b; y = a >>> b; z >>= 1; w >>>= 2; v = a >= b;",
        "f<A<B<C>>>(x);",
        "f<<T>(x: T) => T>(g);",
        "let f: Foo<<T>() => T> = g; new A<<T>() => T>(); a?.b<<T>() => T>();",
        "x = a << b; y = a << b > c; z <<= 1;",
        // Type declarations
        "interface A { a: string }",
        "interface A<T> extends B<T>, C { a?: string; readonly b: number; m(x: T): void; new (x: string): A<T>; (y: number): string; [k: string]: unknown; get g(): number; set s(v: string); }",
        "type A = string;",
        "type A<T> = T extends (infer U)[] ? U : never;",
        "type A = { [K in keyof T as `get${Capitalize<K & string>}`]-?: () => T[K] };",
        "type A = { readonly [K in keyof T]?: T[K] };",
        "type A = { -readonly [K in keyof T]+?: T[K] };",
        "type A = typeof import('x');",
        "type A = import('x').B<C>;",
        "type A = keyof typeof obj;",
        "type A = [a: string, b?: number, ...rest: boolean[]];",
        "type A = [string, number?, ...boolean[]];",
        "type F = new (...args: any[]) => any; type G = abstract new () => void;",
        "type F = <T>(x: T) => T;",
        "type C = A extends infer U extends string ? U : never;",
        "type L = 'a' | \"b\" | 1 | -1 | 1n | true | null | undefined | `x${number}`;",
        "type I = A['b'][number];",
        "type U =\n  | A\n  | B;",
        "type T = this;",
        "type P = (string | number)[];",
        "type O = { a: string, b: number };",
        "type M = { m(): void; n?(): void; 'q': 1; 3: 2; [Symbol.iterator](): Iterator<number> };",
        "let s: unique symbol;",
        "let a: Array<string>= [];",
        // Declarations
        "declare const x: number;",
        "declare let y: string, z: number;",
        "declare function f(): void;",
        "declare class C { m(): void; x: number; }",
        "declare module 'x' { export const a: number; }",
        "declare module 'x';",
        "declare global { interface Window { a: string } }",
        "declare namespace N { const a: number; }",
        "declare enum E { A, B = 2 }",
        "declare const enum F { B = 1 }",
        "declare abstract class A { abstract m(): void }",
        "namespace N { export type A = 1 }",
        "namespace A.B { export interface X {} }",
        "namespace N {}",
        "export declare function f(): void;",
        "export declare const x: number;",
        "export interface A {}",
        "export type A = 1;",
        "export default interface X { }",
        "export function f(): void;\nexport function f() {}",
        "function f(a: string): void;\nfunction f(a: number): void;\nfunction f(a: any) {}",
        // Classes
        "class C<T> extends B<T> implements I<T>, J { }",
        "class C extends mixin(A)<T> { }",
        "abstract class A {}",
        "export abstract class A {}",
        "export default abstract class A {}",
        "abstract class A { abstract m(): void; abstract x: number; y = 1 }",
        "class C extends B { x?: number; y!: string; private z = 1; protected w; public v; readonly r = 1; override o() {} static readonly s: number = 1; }",
        "class C { declare x: number; y = 1 }",
        "class C { [k: string]: any; y = 1 }",
        "class C { static [k: string]: any\n y = 1 }",
        "class C { m<T>(this: C, x?: T): void {} get a(): number { return 1 } set a(v: number) {} }",
        "class C { m(): void; m(x?: number) {} }",
        "class C { constructor(a: string); constructor(a: any) {} }",
        "class C { m?(): void {} }",
        "class C { #x: number = 1; static #y?: string; get #z(): number { return 1; } }",
        "class C { static { init(); } }",
        "class C { accessor x: number = 1; }",
        "class C { async *g(): AsyncGenerator<number> {} }",
        "class C { 'quoted': string; 42: number; [computed]: boolean; }",
        "class C { static = 1; get = 2; set; async; declare; abstract; readonly; private; }",
        "class C { x = 1\n private [k] = 2 }",
        "class C { x\n ['a'] }",
        "class C { x: number\n ['a'] }",
        "class C { handler = (e: Event): void => {}; }",
        "const C = class<T> implements I { x: T; };",
        "let x = class extends class extends Object {} {};",
        // Modules
        "import type A from 'a';",
        "import type { A, B } from 'a';",
        "import type * as ns from 'a';",
        "import { type A, B } from 'x'; export { type C };",
        "import { B, type A } from 'x';",
        "import { B, type A, } from 'x';",
        "import { type A } from 'x';",
        "import { type as } from 'x'; import { type as as } from 'x'; import { type as x } from 'x';",
        "import type from 'x'; import type, { a } from 'y';",
        "import x, { type Y } from 'x';",
        "import data from './data.json' with { type: 'json' };",
        "import type X = require('x');",
        "export type * from 'x'; export type * as ns from 'x'; export type { A } from 'x';",
        "export { a, type b as c } from 'x';",
        "export * from 'x'; export * as y from 'y';",
        "export default function <T>(x: T): T { return x; }",
        "export default class<T> { }",
        "export default (a: number): number => a;",
        "export const up = async (db: Db): Promise<void> => {};",
        // Statement ASI
        "let x = 1\ninterface A {}\n(foo)()",
        "let x = 1\ntype A = 1\n[1].map(x=>x)",
        "let x = 1\ntype A = 1\n`t`",
        "let x = 1\ntype A = 1\n+1",
        "let x = 1\ntype A = 1\n-1",
        "let x = 1\ntype A = 1\n/re/.test(s)",
        "let x = 1\ndeclare const y: 1\n(foo)",
        "let x = 1\nimport type A from 'a'\n(foo)",
        "let x = 1\nexport type { A }\n(foo)",
        "let x = 1\nfunction f(): void\n(foo)",
        "let x = 1\ntype A = 1\nfoo",
        "x;\ninterface A {}\n(foo)",
        "x\ntype A = 1;\n(foo)",
        "x\ntype A = 1\n\n(foo)",
        "interface A {}\n(foo)()",
        // Contextual keywords as identifiers
        "type\nA = 1",
        "declare\nfoo",
        "let type = 1; type = 2; type++;",
        "let declare = 1; declare(x); declare.x;",
        "let as = 1; as as any;",
        "let interface_ = 1, abstract = 2, module = 3, namespace = 4; abstract\nclass A {}",
        "module.exports = { up };",
        "module in cache || load();",
        "declare in x;",
        "namespace in x;",
        "using x: Disposable = foo();",
        "await using x: Disposable = foo();",
        "using\nx = 1;",
        "let using = 1; using in x;",
        "type X = (readonly [a]);",
        "let satisfies = 1; x = satisfies satisfies number;",
        "let of = [], get = 1, set = 2, from = 3; for (const x of of) {}",
        // JavaScript that must survive untouched
        "const re = /ab+c/gi, d = a / b / c, e = x </ab>/.source;",
        "const s = `a${b}c${`d${e}`}`;",
        "const n = 1_000_000 + 0x1f + 0b10 + 0o7 + 1e3 + .5 + 10n;",
        "label: for (;;) { break label; }",
        "switch (x) { case 1: f(); break; default: g(); }",
        "do x++; while (x < 3)",
        "const o = { a, b: 1, [c]: 2, ...d, get e() { return 1; }, set e(v) {}, async f() {}, *g() {}, async *h() {}, 'i': 3, 4: 5 };",
        "const { a = 1, b: { c } = {}, ...rest } = o; [a, b] = [b, a];",
        "x ??= y; x ||= z; x &&= w; x **= 2;",
        "a?.b?.[c]?.(d);",
        "function f() { new.target; } import.meta.url; await import('./x.js');",
        "if (#x in obj) {}",
        "x = a ? b : c ? d : e;",
        "x = y\n++z",
        "x = function* () { yield; yield x; };",
        "const v = void 0, t = typeof x, d = delete o.p;",
        "// comment: number\n/* type A = 1 */ let x = 1;",
        "let a = '<T>(x)', b = \"as any\";",
        "\r\nlet x: number;\r\ninterface A {\r\n  a: string;\r\n}\r\n",
        "let x: number;\u2028let y: string;",
    ];

    /// <summary>
    /// TypeScript that generates code (enums, namespaces with values, parameter properties, <c>import x = ...</c>,
    /// <c>export =</c>), or whose meaning erasing could change (<c>&lt;T&gt;expr</c>), and plain syntax errors: Node.js and
    /// we both refuse it. Each was checked against Node.js 24.
    /// </summary>
    public static readonly string[] MustReject =
    [
        // Enums
        "enum Color { Red, Green }",
        "const enum E { A = 1 }",
        "export enum E { A }",
        // Namespaces with values, and the old `module Foo` form
        "namespace N { export const a = 1; }",
        "namespace N { const a = 1; }",
        "namespace A.B { export const x = 1; }",
        "export namespace N { export function f() {} }",
        "module Foo { }",
        "module Foo { export const a = 1; }",
        "declare module Foo { }",
        // Parameter properties, and parameter modifiers anywhere else
        "class C { constructor(public a: number) {} }",
        "class C { constructor(private readonly a: number) {} }",
        "class C { constructor(readonly a: number) {} }",
        "class C { constructor(protected a?: number) {} }",
        "class C { constructor(override a: number) {} }",
        "abstract class C { constructor(public a: number) {} }",
        "class C { constructor(public a: number); constructor(a: any) {} }",
        "function f(public a: number) {}",
        "class C { m(private a: number) {} }",
        // Angle-bracket type assertions
        "const u = <User>value;",
        "const u = <any>{ name: 'a' };",
        "const n = <number><unknown>x;",
        "let a = <T,>(x) => x; let b = <T>x;",
        "const v = <T>(x + 1);",
        "const v = <T>(x) + 1;",
        // import x = ... and export =
        "import x = require('x');",
        "import A = N.B;",
        "export import A = N.B;",
        "export = foo;",
        // Syntax errors
        "let x: number = ;",
        "type A = ;",
        // ... including in the body of a generic arrow function with untyped parameters
        "const f = <T>(x) => {\n  const y = 1 +;\n}",
        "const f = <T>() => {\n  const y = 1 +;\n}",
        "const f = <T>(x) => 1 +;",
        "const f = <T>(x, y) => x +;",
    ];

    /// <summary>
    /// Where we deliberately differ from Node.js. Each case says what we do (<c>error: </c> and the start of the message
    /// when we refuse it) and why. The test checks we still do it and Node.js still doesn't, so a Node.js release that
    /// closes a difference is noticed (move the case to <see cref="Corpus"/> or <see cref="MustReject"/>).
    /// </summary>
    public static readonly (string Source, string Ours, string Why)[] Differences =
    [
        ("let done\n!done && (flag = 'ran')",
         "let done\n!done && (flag = 'ran')",
         "Node.js reads the ! as a definite assignment and fails; TypeScript only does on the same line, so the ! stays."),
        ("const x = async <T>\n(x: T) => x;",
         "const x = async (  \n x   ) => x;",
         "Node.js leaves `async` then a line break before the parameters, which isn't valid JavaScript; we move the ( up."),
        ("class C extends B<<T>() => T> {}",
         "class C extends B             {}",
         "Type arguments starting <<, valid TypeScript that Node.js fails to read."),
        ("@dec class C {}",
         "error: test.ts:1:1: Decorators aren't supported.",
         "Node.js passes decorators through, but neither V8 nor Jint can run them; we say so where they are."),
        ("class C { m(@inject x: number) {} }",
         "error: test.ts:1:13: Decorators aren't supported.",
         "As above, for a parameter decorator."),
    ];

    [Fact]
    public async Task Erasing_matches_node()
    {
        var node = await StripWithNodeOrSkip(Corpus);

        var mismatches = new List<string>();
        for (var i = 0; i < Corpus.Length; i++)
        {
            var actual = Erase(Corpus[i]);
            if (actual != node[i])
            {
                mismatches.Add($"{JsonSerializer.Serialize(Corpus[i])}\n  node: {JsonSerializer.Serialize(node[i])}\n  ours: {JsonSerializer.Serialize(actual)}");
            }
        }

        mismatches.ShouldBeEmpty(string.Join("\n", mismatches));
    }

    [Fact]
    public async Task What_node_refuses_we_refuse()
    {
        var node = await StripWithNodeOrSkip(MustReject);

        var mismatches = new List<string>();
        for (var i = 0; i < MustReject.Length; i++)
        {
            var actual = Erase(MustReject[i]);
            if (!node[i].StartsWith("error: ", StringComparison.Ordinal) || !actual.StartsWith("error: ", StringComparison.Ordinal))
            {
                mismatches.Add($"{JsonSerializer.Serialize(MustReject[i])}\n  node: {JsonSerializer.Serialize(node[i])}\n  ours: {JsonSerializer.Serialize(actual)}");
            }
        }

        mismatches.ShouldBeEmpty(string.Join("\n", mismatches));
    }

    [Fact]
    public async Task The_deliberate_differences_still_hold()
    {
        var node = await StripWithNodeOrSkip(Differences.Select(d => d.Source).ToArray());

        var mismatches = new List<string>();
        for (var i = 0; i < Differences.Length; i++)
        {
            var (source, ours, why) = Differences[i];
            var actual = Erase(source);
            if (!actual.StartsWith(ours, StringComparison.Ordinal) || (ours.StartsWith("error: ", StringComparison.Ordinal) != actual.StartsWith("error: ", StringComparison.Ordinal)))
            {
                mismatches.Add($"{JsonSerializer.Serialize(source)} ({why})\n  expected: {JsonSerializer.Serialize(ours)}\n  ours: {JsonSerializer.Serialize(actual)}");
            }
            else if (node[i] == actual || (node[i].StartsWith("error: ", StringComparison.Ordinal) && actual.StartsWith("error: ", StringComparison.Ordinal)))
            {
                mismatches.Add($"{JsonSerializer.Serialize(source)}: Node.js now agrees with us ({JsonSerializer.Serialize(node[i])}); it's no longer a difference.");
            }
        }

        mismatches.ShouldBeEmpty(string.Join("\n", mismatches));
    }

    private static string Erase(string source)
    {
        try
        {
            return TypeScriptEraser.Erase(source, "test.ts");
        }
        catch (ScriptException e)
        {
            return "error: " + e.Message;
        }
    }

    /// <summary>
    /// Node.js's output for each source (or <c>error: </c> and its message). Skips the test when Node.js can't strip
    /// types, unless the <c>CI</c> environment variable is set: CI installs Node.js so that these tests run.
    /// </summary>
    private static async Task<string[]> StripWithNodeOrSkip(string[] sources)
    {
        var (results, problem) = await StripWithNode(sources);
        if (results is not null)
        {
            return results;
        }

        var ci = Environment.GetEnvironmentVariable("CI");
        Assert.False(
            !string.IsNullOrEmpty(ci) && !ci.Equals("false", StringComparison.OrdinalIgnoreCase),
            $"The CI environment variable is set, and CI must run the Node.js comparison, but {problem}");
        Assert.Skip($"{problem} (it's needed for the Node.js comparison).");
        return [];
    }

    private static async Task<(string[]? Results, string Problem)> StripWithNode(string[] sources)
    {
        var start = new ProcessStartInfo("node", ["--no-warnings", "-e", Script])
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };

        Process? process;
        try
        {
            process = Process.Start(start);
        }
        catch (Win32Exception e)
        {
            return (null, $"Node.js couldn't be started: {e.Message}");
        }

        using (process)
        {
            if (process is null)
            {
                return (null, "Node.js couldn't be started.");
            }

            var cancellationToken = TestContext.Current.CancellationToken;
            await process.StandardInput.WriteAsync(JsonSerializer.Serialize(sources).AsMemory(), cancellationToken);
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var error = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken);
            if (process.ExitCode == 2)
            {
                return (null, "Node.js has no module.stripTypeScriptTypes (22.15+ or 24+ has).");
            }

            if (process.ExitCode != 0)
            {
                return (null, $"Node.js failed (exit code {process.ExitCode}): {await error}");
            }

            using var json = JsonDocument.Parse(await output);
            var results = json.RootElement.EnumerateArray()
                .Select(r => r.TryGetProperty("output", out var o) ? o.GetString()! : "error: " + r.GetProperty("error").GetString())
                .ToArray();
            return (results, "");
        }
    }
}
