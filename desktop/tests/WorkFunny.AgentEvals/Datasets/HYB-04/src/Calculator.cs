namespace FinanceMath;

public static class Calculator
{
    public static decimal Add(decimal a, decimal b) => a + b;

    public static decimal Subtract(decimal a, decimal b) => a - b;

    public static decimal Multiply(decimal a, decimal b) => a * b;

    public static decimal Divide(decimal dividend, decimal divisor)
    {
        if (divisor == 0m)
        {
            throw new DivideByZeroException("Divisor cannot be zero.");
        }
        return dividend / divisor;
    }

    public static decimal CompoundInterest(decimal principal, decimal annualRate, int years)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(principal);
        ArgumentOutOfRangeException.ThrowIfNegative(years);
        double factor = Math.Pow(1.0 + (double)annualRate, years);
        return Math.Round(principal * (decimal)factor, 2, MidpointRounding.AwayFromZero);
    }
}