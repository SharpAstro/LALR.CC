using System;
using System.Linq;
using LALR.CC.LexicalGrammar;
using Xunit;

namespace LALR.CC.Tests;

public class PreprocessorExpressionEvaluatorTests
{
    private static Item[] Tokens(string expression)
        => expression.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(t => new Item(1, t))
            .ToArray();

    private static bool Evaluate(string expression)
        => PreprocessorExpressionEvaluator.Evaluate(Tokens(expression), _ => false);

    [Theory]
    // Constants: every radix, any u/l suffix, up to 2^64 - 1.
    [InlineData("18446744073709551615 > 9223372036854775807")]
    [InlineData("0xFFFFFFFFFFFFFFFF == 18446744073709551615")]
    [InlineData("01777777777777777777777 == 18446744073709551615")]
    [InlineData("010 == 8")]
    [InlineData("0 == 0u")]
    [InlineData("0xFFu == 255")]
    [InlineData("0x10UL == 16")]
    [InlineData("010LLu == 8")]
    // The usual arithmetic conversions.
    [InlineData("- 1 > 0u")]
    [InlineData("( 1 ? - 1 : 0u ) > 0")]
    [InlineData("( 0 ? 0u : - 1 ) > 0")]
    [InlineData("- 1 / 2u == 9223372036854775807")]
    [InlineData("- 1 % 2u == 1")]
    [InlineData("- 1 * 1u > 0")]
    [InlineData("- 1 + 0u > 0")]
    [InlineData("( - 1 & - 1u ) > 0")]
    [InlineData("( - 1 ^ 0u ) > 0")]
    [InlineData("( - 1 | 0u ) > 0")]
    [InlineData("- 1 >= 1u")]
    [InlineData("1u <= - 1")]
    [InlineData("- 1 != 1u")]
    // Shifts take the type of the left operand only.
    [InlineData("- 1 >> 1u == - 1")]
    [InlineData("( 0u - 1 ) >> 63 == 1")]
    // Unary operators keep the operand type.
    [InlineData("~ 0u == 18446744073709551615")]
    [InlineData("- 1u > 0")]
    [InlineData("+ 0u - 1 > 0")]
    // Comparisons, ! && || and defined give a signed 0 or 1.
    [InlineData("( 2u > 1 ) - 2 < 0")]
    [InlineData("( 1u == 1u ) - 2 < 0")]
    [InlineData("! 0u - 2 < 0")]
    [InlineData("( 1u && 1u ) - 2 < 0")]
    [InlineData("( 1u || 0u ) - 2 < 0")]
    [InlineData("defined X - 1 < 0")]
    // Signed arithmetic is as before.
    [InlineData("- 9223372036854775807 - 1 < 0")]
    [InlineData("- 7 / 2 == - 3")]
    [InlineData("7 / - 2 == - 3")]
    [InlineData("- 7 % 2 == - 1")]
    [InlineData("7 % - 2 == 1")]
    // The right operand of a shift does not decide its type.
    [InlineData("( 1 << 1u ) - 3 < 0")]
    [InlineData("( 1u << 1 ) - 3 > 0")]
    // Signed overflow wraps.
    [InlineData("( - 9223372036854775807 - 1 ) / - 1 == - 9223372036854775807 - 1")]
    [InlineData("( - 9223372036854775807 - 1 ) % - 1 == 0")]
    // An operand C does not evaluate may divide by zero.
    [InlineData("1 || 1 / 0")]
    [InlineData("! ( 0 && 1 % 0 )")]
    [InlineData("1 ? 1 : 1 / 0")]
    [InlineData("0 ? 1 % 0 : 1")]
    [InlineData("1 || ( 0 && 1 ) || 1 / 0")]
    [InlineData("1 || ( 1 ? 1 / 0 : 0 )")]
    // It still decides the type of ?:.
    [InlineData("( 1 ? - 1 : 1u / 0 ) > 0")]
    public void TrueExpressions(string expression) => Assert.True(Evaluate(expression));

    [Theory]
    [InlineData("- 1 > 0")]
    [InlineData("- 1 < 0u")]
    [InlineData("18446744073709551616")] // past 64 bits, reads as 0
    [InlineData("0x10000000000000000")]
    [InlineData("02000000000000000000000")]
    [InlineData("08")] // no octal constant, reads as 0
    [InlineData("019")]
    public void FalseExpressions(string expression) => Assert.False(Evaluate(expression));

    // A host rewrite may hand back a token that carries its own minus sign.
    [Theory]
    [InlineData("-5 < 0")]
    [InlineData("-5u < 0")]
    [InlineData("-010 == - 8")]
    [InlineData("-9223372036854775808 < 0")]
    public void SignedTokensAreSignedValues(string expression) => Assert.True(Evaluate(expression));

    [Fact]
    public void RewrittenLimitsCompareAsUnsigned()
    {
        var result = PreprocessorExpressionEvaluator.Evaluate(
            Tokens("ULLONG_MAX > LLONG_MAX"),
            _ => false,
            t => (string)t.Content switch
            {
                "ULLONG_MAX" => [new Item(1, "18446744073709551615uL")],
                "LLONG_MAX" => [new Item(1, "9223372036854775807L")],
                _ => [t],
            });

        Assert.True(result);
    }

    [Theory]
    [InlineData("1 / 0")]
    [InlineData("1u % 0u")]
    [InlineData("0 || 1 / 0")]
    [InlineData("1 && 1 % 0")]
    [InlineData("1 ? 1 / 0 : 0")]
    [InlineData("0 ? 0 : 1 / 0")]
    // Evaluated again after an operand that was not.
    [InlineData("( 0 && 1 ) + 1 / 0")]
    public void DivisionByZeroThrows(string expression)
        => Assert.Throws<DivideByZeroException>(() => Evaluate(expression));
}
