using System;
using System.Collections.Generic;
using System.Globalization;

namespace LALR.CC.LexicalGrammar;

/// <summary>
/// Constant-expression evaluator for <c>#if</c> / <c>#elif</c> arguments.
/// Built as a small recursive-descent parser over the collected directive
/// args, supporting the C preprocessor's standard expression sub-language:
/// integer literals, <c>defined(NAME)</c> / <c>defined NAME</c>, arithmetic,
/// comparison, logical, bitwise, and ternary operators, with parentheses.
/// </summary>
/// <remarks>
/// <para>
/// Object-like macro expansion happens via the optional <c>rewrite</c>
/// callback — typically the host <c>IPreprocessor.Rewrite</c> hook. Each
/// arg token is run through it before parsing so <c>#if VERSION &gt;= 2</c>
/// (where <c>VERSION</c> is a <c>#define</c>'d to <c>2</c>) evaluates as
/// <c>2 &gt;= 2</c> = true. Function-like macros in <c>#if</c> are
/// not yet supported — those are a rare-enough edge case to defer.
/// </para>
/// <para>
/// Identifiers that aren't <c>defined</c> sub-expressions and aren't
/// numbers evaluate to <c>0</c> — matches the C standard rule "any
/// identifier remaining after macro expansion has the value 0".
/// </para>
/// <para>
/// Arithmetic is done in <c>intmax_t</c> or <c>uintmax_t</c> (64 bits), as
/// C11 6.10.1p4 says. A constant is unsigned when it has a <c>u</c> suffix or
/// is past <c>long.MaxValue</c>, and the operators apply the usual arithmetic
/// conversions: when either operand is unsigned, so is the operation.
/// Comparisons, <c>!</c>, <c>&amp;&amp;</c>, <c>||</c> and <c>defined</c>
/// give a signed 0 or 1. Integer overflow wraps, <c>INTMAX_MIN / -1</c>
/// included (its remainder is 0). Division by zero throws and callers see the
/// exception bubble up, except in an operand C does not evaluate: the right
/// side of a decided <c>&amp;&amp;</c> or <c>||</c>, and the arm of
/// <c>?:</c> not taken.
/// </para>
/// <para>
/// A token that carries its own sign (only a host rewrite hands one back) is
/// a signed value, whatever its suffix: <c>-5u</c> reads as the signed -5.
/// </para>
/// </remarks>
public static class PreprocessorExpressionEvaluator
{
    /// <summary>
    /// Evaluate <paramref name="args"/> as a C preprocessor constant
    /// expression. Returns the truthy result (non-zero → true). The
    /// optional <paramref name="rewrite"/> callback is applied to each
    /// token before parsing — pass the host <c>IPreprocessor.Rewrite</c>
    /// hook so object-like macros expand in #if expressions.
    /// </summary>
    public static bool Evaluate(
        IReadOnlyList<Item> args,
        Func<string, bool> isDefined,
        Func<Item, IEnumerable<Item>> rewrite = null,
        Func<string, IReadOnlyList<Item>, IEnumerable<Item>> expandFuncMacro = null)
    {
        if (args == null || args.Count == 0)
        {
            return false;
        }

        // Pre-expand object-like macros. `defined(X)` and `defined X` MUST
        // be evaluated against the original name (real C — defined is
        // checked BEFORE macro expansion). We special-case that here: keep
        // a copy of the original tokens and skip rewrite for the operand
        // of a `defined` directive. Implementation: a single-pass walk
        // that splices in non-defined tokens' rewrites.
        var expanded = new List<Item>();
        for (var i = 0; i < args.Count; i++)
        {
            var t = args[i];
            var content = t.Content as string;
            if (content == "defined")
            {
                // Keep `defined` and its argument (one ID or `( ID )`) verbatim.
                expanded.Add(t);
                i++;
                if (i < args.Count && (args[i].Content as string) == "(")
                {
                    expanded.Add(args[i]); // (
                    i++;
                    if (i < args.Count) { expanded.Add(args[i]); } // NAME
                    i++;
                    if (i < args.Count && (args[i].Content as string) == ")") { expanded.Add(args[i]); }
                }
                else if (i < args.Count)
                {
                    expanded.Add(args[i]); // bare NAME
                }
                continue;
            }
            // Function-like macro expansion: IDENT ( args-to-balance ).
            // Object-like rewrite handles bare identifiers; function-like
            // macros need paren-balanced argument collection, which can't
            // be done one token at a time — we consume the arg list here.
            if (expandFuncMacro != null
                && content is not null && IsIdent(content) && i + 1 < args.Count
                && (args[i + 1].Content as string) == "(")
            {
                // Collect paren-balanced arguments.
                var argTokens = new List<Item>();
                var depth = 1;
                i += 2; // skip IDENT and opening (
                while (i < args.Count && depth > 0)
                {
                    var at = args[i].Content as string;
                    if (at == "(") depth++;
                    else if (at == ")") { depth--; if (depth == 0) break; }
                    argTokens.Add(args[i]);
                    i++;
                }
                // i now points at the closing ) (consumed by the loop),
                // or past end. Expand the macro with its arguments.
                foreach (var et in expandFuncMacro(content, argTokens))
                { if (et != null) { expanded.Add(et); } }
                continue;
            }
            if (rewrite != null)
            {
                foreach (var et in rewrite(t)) { if (et != null) { expanded.Add(et); } }
            }
            else
            {
                expanded.Add(t);
            }
        }

        var parser = new Parser(expanded, isDefined);
        var value = parser.ParseTernary();
        return value.IsTrue;
    }

    private static bool IsIdent(string s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        var c = s[0];
        return (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || c == '_';
    }

    /// <summary>A 64-bit value of <c>intmax_t</c> or <c>uintmax_t</c>.</summary>
    private readonly struct Value(ulong bits, bool isUnsigned)
    {
        public ulong Bits { get; } = bits;
        public bool IsUnsigned { get; } = isUnsigned;
        public bool IsTrue => Bits != 0;

        public static Value Signed(long value) => new(unchecked((ulong)value), false);
        public static Value Bool(bool value) => new(value ? 1UL : 0UL, false);
    }

    private sealed class Parser
    {
        private readonly IReadOnlyList<Item> _tokens;
        private readonly Func<string, bool> _isDefined;
        private int _pos;
        // Above 0 inside an operand C does not evaluate: it is parsed for its
        // type only, so a division by zero there is no error.
        private int _unevaluated;

        public Parser(IReadOnlyList<Item> tokens, Func<string, bool> isDefined)
        {
            _tokens = tokens;
            _isDefined = isDefined;
        }

        private string Peek() => _pos < _tokens.Count ? _tokens[_pos].Content as string : null;
        private string Consume()
        {
            var s = _pos < _tokens.Count ? _tokens[_pos].Content as string : null;
            _pos++;
            return s;
        }
        private bool TryConsume(string s)
        {
            if (Peek() == s) { _pos++; return true; }
            return false;
        }

        // Precedence ladder (low → high), matches the C preprocessor:
        //   ternary > || > && > | > ^ > & > == != > < > <= >= > << >> > + -
        //   > * / % > unary (! ~ + -) > primary

        public Value ParseTernary()
        {
            var cond = ParseLOr();
            if (TryConsume("?"))
            {
                var thenV = ParseOperand(ParseTernary, !cond.IsTrue);
                var elseV = TryConsume(":") ? ParseOperand(ParseTernary, cond.IsTrue) : Value.Signed(0);
                // Both arms decide the type, the arm not taken included.
                return new Value(cond.IsTrue ? thenV.Bits : elseV.Bits, thenV.IsUnsigned || elseV.IsUnsigned);
            }
            return cond;
        }

        private Value ParseOperand(Func<Value> parse, bool unevaluated)
        {
            if (unevaluated) { _unevaluated++; }
            var value = parse();
            if (unevaluated) { _unevaluated--; }
            return value;
        }

        private Value ParseLOr()
        {
            var l = ParseLAnd();
            while (TryConsume("||"))
            {
                var r = ParseOperand(ParseLAnd, l.IsTrue);
                l = Value.Bool(l.IsTrue || r.IsTrue);
            }
            return l;
        }

        private Value ParseLAnd()
        {
            var l = ParseBOr();
            while (TryConsume("&&"))
            {
                var r = ParseOperand(ParseBOr, !l.IsTrue);
                l = Value.Bool(l.IsTrue && r.IsTrue);
            }
            return l;
        }

        private Value ParseBOr()
        {
            var l = ParseBXor();
            while (Peek() == "|" && !LookaheadIs("||"))
            {
                _pos++;
                var r = ParseBXor();
                l = new Value(l.Bits | r.Bits, l.IsUnsigned || r.IsUnsigned);
            }
            return l;
        }

        private Value ParseBXor()
        {
            var l = ParseBAnd();
            while (TryConsume("^"))
            {
                var r = ParseBAnd();
                l = new Value(l.Bits ^ r.Bits, l.IsUnsigned || r.IsUnsigned);
            }
            return l;
        }

        private Value ParseBAnd()
        {
            var l = ParseEqu();
            while (Peek() == "&" && !LookaheadIs("&&"))
            {
                _pos++;
                var r = ParseEqu();
                l = new Value(l.Bits & r.Bits, l.IsUnsigned || r.IsUnsigned);
            }
            return l;
        }

        private Value ParseEqu()
        {
            var l = ParseRel();
            while (true)
            {
                // Equal bits are equal values under either type.
                if (TryConsume("==")) { l = Value.Bool(l.Bits == ParseRel().Bits); }
                else if (TryConsume("!=")) { l = Value.Bool(l.Bits != ParseRel().Bits); }
                else { return l; }
            }
        }

        private Value ParseRel()
        {
            var l = ParseShift();
            while (true)
            {
                if (TryConsume("<=")) { l = Value.Bool(Compare(l, ParseShift()) <= 0); }
                else if (TryConsume(">=")) { l = Value.Bool(Compare(l, ParseShift()) >= 0); }
                else if (Peek() == "<" && !LookaheadIs("<<")) { _pos++; l = Value.Bool(Compare(l, ParseShift()) < 0); }
                else if (Peek() == ">" && !LookaheadIs(">>")) { _pos++; l = Value.Bool(Compare(l, ParseShift()) > 0); }
                else { return l; }
            }
        }

        private static int Compare(Value l, Value r)
            => l.IsUnsigned || r.IsUnsigned
                ? l.Bits.CompareTo(r.Bits)
                : unchecked((long)l.Bits).CompareTo(unchecked((long)r.Bits));

        private Value ParseShift()
        {
            var l = ParseAdd();
            while (true)
            {
                // The result has the type of the left operand only.
                if (TryConsume("<<")) { l = new Value(l.Bits << unchecked((int)ParseAdd().Bits), l.IsUnsigned); }
                else if (TryConsume(">>"))
                {
                    var count = unchecked((int)ParseAdd().Bits);
                    var bits = l.IsUnsigned ? l.Bits >> count : unchecked((ulong)((long)l.Bits >> count));
                    l = new Value(bits, l.IsUnsigned);
                }
                else { return l; }
            }
        }

        private Value ParseAdd()
        {
            var l = ParseMul();
            while (true)
            {
                // Two's complement: + - * give the same bits under either type.
                if (TryConsume("+")) { var r = ParseMul(); l = new Value(unchecked(l.Bits + r.Bits), l.IsUnsigned || r.IsUnsigned); }
                else if (TryConsume("-")) { var r = ParseMul(); l = new Value(unchecked(l.Bits - r.Bits), l.IsUnsigned || r.IsUnsigned); }
                else { return l; }
            }
        }

        private Value ParseMul()
        {
            var l = ParseUnary();
            while (true)
            {
                if (TryConsume("*")) { var r = ParseUnary(); l = new Value(unchecked(l.Bits * r.Bits), l.IsUnsigned || r.IsUnsigned); }
                else if (TryConsume("/")) { l = Divide(l, ParseUnary()); }
                else if (TryConsume("%")) { l = Remainder(l, ParseUnary()); }
                else { return l; }
            }
        }

        private Value Divide(Value l, Value r)
        {
            var isUnsigned = l.IsUnsigned || r.IsUnsigned;
            if (r.Bits == 0 && _unevaluated > 0) { return new Value(0, isUnsigned); }
            if (isUnsigned) { return new Value(l.Bits / r.Bits, true); }
            var divisor = unchecked((long)r.Bits);
            // .NET throws on long.MinValue / -1 even unchecked; negating wraps.
            return divisor == -1
                ? new Value(unchecked(0UL - l.Bits), false)
                : Value.Signed(unchecked((long)l.Bits) / divisor);
        }

        private Value Remainder(Value l, Value r)
        {
            var isUnsigned = l.IsUnsigned || r.IsUnsigned;
            if (r.Bits == 0 && _unevaluated > 0) { return new Value(0, isUnsigned); }
            if (isUnsigned) { return new Value(l.Bits % r.Bits, true); }
            var divisor = unchecked((long)r.Bits);
            // .NET throws on long.MinValue % -1 too; any value % -1 is 0.
            return Value.Signed(divisor == -1 ? 0 : unchecked((long)l.Bits) % divisor);
        }

        private Value ParseUnary()
        {
            if (TryConsume("!")) { return Value.Bool(!ParseUnary().IsTrue); }
            if (TryConsume("~")) { var v = ParseUnary(); return new Value(~v.Bits, v.IsUnsigned); }
            if (TryConsume("-")) { var v = ParseUnary(); return new Value(unchecked(0UL - v.Bits), v.IsUnsigned); }
            if (TryConsume("+")) { return ParseUnary(); }
            return ParsePrimary();
        }

        private Value ParsePrimary()
        {
            var t = Peek();
            if (t == null) { return Value.Signed(0); }
            if (t == "(")
            {
                _pos++;
                var v = ParseTernary();
                TryConsume(")");
                return v;
            }
            if (t == "defined")
            {
                _pos++;
                return ParseDefined();
            }
            // Integer literal?
            if (TryParseInt(t, out var intVal))
            {
                _pos++;
                return intVal;
            }
            // Unresolved identifier → 0 (matches the C standard rule).
            _pos++;
            return Value.Signed(0);
        }

        private Value ParseDefined()
        {
            string name;
            if (TryConsume("("))
            {
                name = Consume();
                TryConsume(")");
            }
            else
            {
                name = Consume();
            }
            return Value.Bool(_isDefined(name));
        }

        private bool LookaheadIs(string twoChar)
        {
            // Hand-rolled tiny lookahead: when `&` appears alone we may need
            // to distinguish from `&&` if the lexer emitted them as one or
            // two tokens. Within the directive arg stream (collected from
            // the byte lexer) `&&` should already be one token; this guard
            // is defense-in-depth.
            return _pos + 1 < _tokens.Count
                && (_tokens[_pos].Content as string) == twoChar.Substring(0, 1)
                && (_tokens[_pos + 1].Content as string) == twoChar.Substring(1, 1);
        }

        private static bool TryParseInt(string s, out Value value)
        {
            value = default;
            if (string.IsNullOrEmpty(s)) { return false; }
            var digits = s.AsSpan().Trim();
            // A host rewrite may hand back a token with its own sign: a signed value.
            var sign = digits.Length > 0 && digits[0] is '-' or '+' ? digits[0] : '\0';
            if (sign != '\0') { digits = digits[1..]; }
            // Strip trailing C int suffixes (u, U, l, L, ll, LL, ul, UL, ull, ULL).
            var hasU = false;
            while (digits.Length > 0 && digits[^1] is 'u' or 'U' or 'l' or 'L')
            {
                hasU |= digits[^1] is 'u' or 'U';
                digits = digits[..^1];
            }
            if (!TryParseMagnitude(digits, out var magnitude)) { return false; }

            if (sign == '\0')
            {
                value = new Value(magnitude, hasU || magnitude > long.MaxValue);
                return true;
            }
            var limit = sign == '-' ? 1UL << 63 : long.MaxValue;
            if (magnitude > limit) { return false; }
            value = new Value(sign == '-' ? unchecked(0UL - magnitude) : magnitude, false);
            return true;
        }

        // Hex with a 0x prefix, octal with a leading 0, else decimal. False for
        // what is no constant or does not fit 64 bits.
        private static bool TryParseMagnitude(ReadOnlySpan<char> digits, out ulong magnitude)
        {
            magnitude = 0;
            if (digits.Length == 0) { return false; }
            if (digits.Length > 2 && digits[0] == '0' && digits[1] is 'x' or 'X')
            {
                return ulong.TryParse(digits[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out magnitude);
            }
            if (digits[0] != '0')
            {
                return ulong.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out magnitude);
            }
            foreach (var c in digits)
            {
                if (c is < '0' or > '7' || magnitude > ulong.MaxValue >> 3) { return false; }
                magnitude = (magnitude << 3) | (uint)(c - '0');
            }
            return true;
        }
    }
}
