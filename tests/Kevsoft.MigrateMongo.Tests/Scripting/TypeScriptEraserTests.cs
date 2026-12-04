using Kevsoft.MigrateMongo.Scripting;
using Shouldly;

namespace Kevsoft.MigrateMongo.Tests.Scripting;

public sealed class TypeScriptEraserTests
{
    [Theory]
    // Annotations
    [InlineData("let x: number = 1;", "let x         = 1;")]
    [InlineData("let x!: number;", "let x         ;")]
    [InlineData("const { a }: { a: string } = o;", "const { a }                = o;")]
    [InlineData("function f(a: number, b?: string, ...c: T[]): void {}", "function f(a        , b         , ...c     )       {}")]
    [InlineData("function f(this: Window, a: number) {}", "function f(              a        ) {}")]
    [InlineData("function f(v: unknown): asserts v is string {}", "function f(v         )                      {}")]
    [InlineData("function f(v: unknown): v is string { return true; }", "function f(v         )              { return true; }")]
    [InlineData("try {} catch (e: unknown) {}", "try {} catch (e         ) {}")]
    [InlineData("for (let i: number = 0; i < n; i++) {}", "for (let i         = 0; i < n; i++) {}")]
    [InlineData("let s: unique symbol;", "let s               ;")]
    // Arrows
    [InlineData("const f = <T,>(x: T): T => x;", "const f =     (x   )    => x;")]
    [InlineData("const f = async (a: number): Promise<void> => {};", "const f = async (a        )                => {};")]
    [InlineData("const f = ({ a }: { a: number }) => a;", "const f = ({ a }               ) => a;")]
    [InlineData("const f = (a): \n T => a;", "const f = (a   \n ) => a;")]
    [InlineData("x = a ? (b): c => d : e;", "x = a ? (b)    => d : e;")]
    [InlineData("x = a ? (b) : c => d;", "x = a ? (b) : c => d;")]
    // Assertions and non-null
    [InlineData("let a = b as unknown as T;", "let a = b                ;")]
    [InlineData("let a = b as const;", "let a = b         ;")]
    [InlineData("let a = b satisfies T;", "let a = b            ;")]
    [InlineData("let a = b!.c!;", "let a = b .c ;")]
    [InlineData("let a = <T>b;", "let a =    b;")]
    [InlineData("let a = <Array<T>>b;", "let a =           b;")]
    [InlineData("let r = a / b as number / c;", "let r = a / b           / c;")]
    // Type arguments and comparisons
    [InlineData("f<T>(x); new A<T>(); f<T>`x`;", "f   (x); new A   (); f   `x`;")]
    [InlineData("const g = f<string>;", "const g = f        ;")]
    [InlineData("a < b > c;", "a < b > c;")]
    [InlineData("a < b > (c);", "a       (c);")]
    [InlineData("x = a >> b >>> c; y >>>= 1; z = a >= b;", "x = a >> b >>> c; y >>>= 1; z = a >= b;")]
    [InlineData("f<A<B<C>>>(x);", "f         (x);")]
    [InlineData("const m = new Map<string, Set<number>>();", "const m = new Map                     ();")]
    // Declarations that are only types
    [InlineData("interface A { a: string }", "                         ")]
    [InlineData("type A<T> = T extends (infer U)[] ? U : never;", "                                              ")]
    [InlineData("declare const x: number;", "                        ")]
    [InlineData("declare module 'x' { export const a: number; }", "                                              ")]
    [InlineData("declare global { interface W {} }", "                                 ")]
    [InlineData("declare enum E { A }", "                    ")]
    [InlineData("namespace N { export type A = 1 }", "                                 ")]
    [InlineData("namespace N { namespace M { type T = 1 } }", "                                          ")]
    [InlineData("export interface A {}", "                     ")]
    [InlineData("export default interface A {}", "                             ")]
    [InlineData("export declare function f(): void;", "                                  ")]
    [InlineData("function f(a: string): void;\nfunction f(a) {}", "                            \nfunction f(a) {}")]
    [InlineData("export as namespace X;", "                      ")]
    // Classes
    [InlineData("class C<T> extends B<T> implements I<T>, J {}", "class C    extends B                       {}")]
    [InlineData("abstract class A { abstract m(): void; x = 1 }", "         class A {                     x = 1 }")]
    [InlineData("class C { private x?: number = 1; readonly y!: string; }", "class C {         x          = 1;          y         ; }")]
    [InlineData("class C extends B { public override m(): void {} }", "class C extends B {                 m()       {} }")]
    [InlineData("class C { declare x: number; [k: string]: any; y = 1 }", "class C {                                      y = 1 }")]
    [InlineData("class C { m(): void; m(x?: number) {} }", "class C {            m(x         ) {} }")]
    [InlineData("class C { #x: number = 1; accessor y: string = ''; }", "class C { #x         = 1; accessor y         = ''; }")]
    [InlineData("class C { static = 1; declare; readonly; }", "class C { static = 1; declare; readonly; }")]
    // Modules
    [InlineData("import type A from 'a';", "                       ")]
    [InlineData("import type * as ns from 'a';", "                             ")]
    [InlineData("import { type A, B } from 'x';", "import {         B } from 'x';")]
    [InlineData("import { B, type A } from 'x';", "import { B,        } from 'x';")]
    [InlineData("import { type A } from 'x';", "import {        } from 'x';")]
    [InlineData("import { type as } from 'x';", "import {         } from 'x';")]
    [InlineData("import { type as as } from 'x';", "import { type as as } from 'x';")]
    [InlineData("import { type as as as } from 'x';", "import {               } from 'x';")]
    [InlineData("import type from 'x';", "import type from 'x';")]
    [InlineData("import type, { a } from 'x';", "import type, { a } from 'x';")]
    [InlineData("import type X = require('x');", "                             ")]
    [InlineData("export type { A } from 'x'; export type * from 'y';", "                                                   ")]
    [InlineData("export { a, type b };", "export { a,        };")]
    // Contextual keywords used as identifiers
    [InlineData("type\nA = 1", "type\nA = 1")]
    [InlineData("let type = 1; type = 2;", "let type = 1; type = 2;")]
    [InlineData("declare(x); declare.y;", "declare(x); declare.y;")]
    [InlineData("let as = 1; as as any;", "let as = 1; as       ;")]
    [InlineData("abstract\nclass A {}", "abstract\nclass A {}")]
    [InlineData("namespace\nN\n{}", "namespace\nN\n{}")]
    [InlineData("module.exports = { up };", "module.exports = { up };")]
    [InlineData("let x = { type: 1, interface: 2, enum: 3 };", "let x = { type: 1, interface: 2, enum: 3 };")]
    // JavaScript that only looks like types
    [InlineData("const re = /a: b/g, d = a / b / c;", "const re = /a: b/g, d = a / b / c;")]
    [InlineData("let s = `${a as string}: ${'b: c'}`;", "let s = `${a          }: ${'b: c'}`;")]
    [InlineData("// x: number\nlet y = '<T>(z)'; /* as any */", "// x: number\nlet y = '<T>(z)'; /* as any */")]
    public void Erases_types_to_spaces(string source, string expected) =>
        TypeScriptEraser.Erase(source, "test.ts").ShouldBe(expected);

    [Theory]
    // An erased statement between two lines that would join into one expression gets a ';'.
    [InlineData("let x = 1\ninterface A {}\n(foo)()", "let x = 1\n;             \n(foo)()")]
    [InlineData("let x = 1\ntype A = 1\n[1].map(f)", "let x = 1\n;         \n[1].map(f)")]
    [InlineData("let x = 1\ntype A = 1\n`t`", "let x = 1\n;         \n`t`")]
    [InlineData("let x = 1\ntype A = 1\n<T>(x: T) => x", "let x = 1\n;         \n   (x   ) => x")]
    [InlineData("let x = 1\ntype A = 1\nfoo", "let x = 1\n          \nfoo")]
    [InlineData("let x = 1;\ntype A = 1\n(foo)", "let x = 1;\n          \n(foo)")]
    [InlineData("let a = b as T\n(c)", "let a = b ;   \n(c)")]
    [InlineData("let a = b as T\n+c", "let a = b     \n+c")]
    [InlineData("let x = { a: 1 } as const\n[0]", "let x = { a: 1 } ;       \n[0]")]
    // Class members too.
    [InlineData("class C { x = 1\n declare y: number\n ['a'] = 2 }", "class C { x = 1\n ;                \n ['a'] = 2 }")]
    [InlineData("class C { x = 1\n private [k] = 2 }", "class C { x = 1\n ;       [k] = 2 }")]
    [InlineData("class C { x\n [k: string]: any\n *g() {} }", "class C { x\n ;               \n *g() {} }")]
    [InlineData("if (a) type B = 1\nelse f()", "if (a) ;         \nelse f()")]
    // But not after a statement that ends with its own }, where JavaScript has a ';' it doesn't need.
    [InlineData("function f() {}\ninterface O {}\n(f)()", "function f() {}\n              \n(f)()")]
    [InlineData("export default async function () {}\ntype A = 1\n[1].map(f)", "export default async function () {}\n          \n[1].map(f)")]
    [InlineData("class C {}\ntype A = 1\n(f)()", "class C {}\n          \n(f)()")]
    [InlineData("{}\ntype A = 1\n(f)()", "{}\n          \n(f)()")]
    [InlineData("if (a) {} else {}\ntype A = 1\n(f)()", "if (a) {} else {}\n          \n(f)()")]
    [InlineData("try {} finally {}\ntype A = 1\n(f)()", "try {} finally {}\n          \n(f)()")]
    [InlineData("switch (a) {}\ntype A = 1\n(f)()", "switch (a) {}\n          \n(f)()")]
    // Expressions that end with } still need it.
    [InlineData("a = function () {}\ntype A = 1\n(f)()", "a = function () {}\n;         \n(f)()")]
    [InlineData("a = class {}\ntype A = 1\n(f)()", "a = class {}\n;         \n(f)()")]
    [InlineData("if (a) b = {}\ntype A = 1\n(f)()", "if (a) b = {}\n;         \n(f)()")]
    public void Keeps_statements_apart(string source, string expected) =>
        TypeScriptEraser.Erase(source, "test.ts").ShouldBe(expected);

    [Fact]
    public void Keeps_every_line_and_column()
    {
        const string source = "\r\nlet x: number;\r\ninterface A {\r\n  a: string;\r\n}\r\nconst f = (a: A,\u2028b: B): void => {};\r\n";

        TypeScriptEraser.Erase(source, "test.ts")
            .ShouldBe("\r\nlet x        ;\r\n             \r\n            \r\n \r\nconst f = (a   ,\u2028b   )       => {};\r\n");
    }

    [Fact]
    public void Moves_the_closing_parenthesis_of_an_arrow_whose_return_type_spans_lines()
    {
        TypeScriptEraser.Erase("const f = (a):\n  Promise<\n    void\n  > => a;", "test.ts")
            .ShouldBe("const f = (a  \n          \n        \n  ) => a;");
    }

    [Theory]
    [InlineData("enum E { A }", "test.ts:1:1: TypeScript enums aren't supported")]
    [InlineData("let x = 1;\n  const enum E { A }", "test.ts:2:3: TypeScript enums aren't supported")]
    [InlineData("export enum E { A }", "test.ts:1:8: TypeScript enums aren't supported")]
    [InlineData("namespace N { export const x = 1 }", "test.ts:1:1: TypeScript namespaces with values aren't supported")]
    [InlineData("\nmodule M { f(); }", "test.ts:2:1: TypeScript namespaces with values aren't supported")]
    [InlineData("class C {\n  constructor(private x: number) {}\n}", "test.ts:2:15: TypeScript parameter properties aren't supported")]
    [InlineData("class C { constructor(readonly x) {} }", "test.ts:1:23: TypeScript parameter properties aren't supported")]
    [InlineData("import x = require('x');", "test.ts:1:1: 'import x = ...' isn't supported")]
    [InlineData("import x = A.B;", "test.ts:1:1: 'import x = ...' isn't supported")]
    [InlineData("export = x;", "test.ts:1:1: 'export =' isn't supported")]
    [InlineData("@dec class C {}", "test.ts:1:1: Decorators aren't supported.")]
    [InlineData("class C {\n\t@dec m() {} }", "test.ts:2:2: Decorators aren't supported.")]
    [InlineData("let x: = 1;", "test.ts:1:8: Unexpected token '='")]
    [InlineData("let s = 'abc", "test.ts:1:9: Unterminated string")]
    public void Rejects_syntax_that_generates_code_with_where_it_is(string source, string expected)
    {
        var error = Should.Throw<ScriptException>(() => TypeScriptEraser.Erase(source, "test.ts"));

        error.Message.ShouldStartWith(expected);
    }

    [Fact]
    public void Suggests_a_replacement_for_an_enum()
    {
        var error = Should.Throw<ScriptException>(() => TypeScriptEraser.Erase("enum Color { Red }", "migrations/1-x.ts"));

        error.Message.ShouldBe(
            "migrations/1-x.ts:1:1: TypeScript enums aren't supported: they generate code, so they can't be erased. " +
            "Use an object with 'as const' instead, e.g. const Color = { Red: 'red', Green: 'green' } as const;");
    }
}
