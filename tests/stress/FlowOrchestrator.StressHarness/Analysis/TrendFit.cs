namespace FlowOrchestrator.StressHarness.Analysis;

/// <summary>Ordinary least-squares fit <c>y = a + b·x</c> with the slope's 95 % confidence interval.</summary>
/// <param name="Intercept">a.</param>
/// <param name="Slope">b.</param>
/// <param name="SlopeCi95">Half-width of the 95 % CI on b (Student t, n − 2 degrees of freedom).</param>
/// <param name="RSquared">Coefficient of determination.</param>
/// <param name="N">Number of points.</param>
internal sealed record LinearFit(double Intercept, double Slope, double SlopeCi95, double RSquared, int N)
{
    /// <summary>Fits <paramref name="xs"/> → <paramref name="ys"/>.</summary>
    /// <param name="xs">Independent values.</param>
    /// <param name="ys">Dependent values (same length).</param>
    /// <returns>The fit; slope CI is <see cref="double.NaN"/> with fewer than three points.</returns>
    public static LinearFit Fit(IReadOnlyList<double> xs, IReadOnlyList<double> ys)
    {
        var n = xs.Count;
        if (n < 2 || ys.Count != n)
        {
            return new LinearFit(double.NaN, double.NaN, double.NaN, double.NaN, n);
        }

        double mx = 0, my = 0;
        for (var i = 0; i < n; i++)
        {
            mx += xs[i];
            my += ys[i];
        }

        mx /= n;
        my /= n;

        double sxx = 0, sxy = 0, syy = 0;
        for (var i = 0; i < n; i++)
        {
            var dx = xs[i] - mx;
            var dy = ys[i] - my;
            sxx += dx * dx;
            sxy += dx * dy;
            syy += dy * dy;
        }

        if (sxx == 0)
        {
            return new LinearFit(double.NaN, double.NaN, double.NaN, double.NaN, n);
        }

        var slope = sxy / sxx;
        var intercept = my - (slope * mx);
        double sse = 0;
        for (var i = 0; i < n; i++)
        {
            var r = ys[i] - (intercept + (slope * xs[i]));
            sse += r * r;
        }

        var r2 = syy == 0 ? 1 : 1 - (sse / syy);
        var ci = n > 2 ? TCritical95(n - 2) * Math.Sqrt(sse / (n - 2) / sxx) : double.NaN;
        return new LinearFit(intercept, slope, ci, r2, n);
    }

    /// <summary>
    /// Fits <c>log(y) = a + k·log(x)</c>: <c>k</c> is the empirical scaling exponent
    /// (<c>y ∝ x^k</c>). Total run time linear in run size gives k ≈ 1; O(n²) gives k ≈ 2.
    /// </summary>
    /// <param name="xs">Sizes (&gt; 0).</param>
    /// <param name="ys">Costs (&gt; 0).</param>
    /// <returns>The fit in log–log space.</returns>
    public static LinearFit FitPowerLaw(IReadOnlyList<double> xs, IReadOnlyList<double> ys)
        => Fit(xs.Select(x => Math.Log(x)).ToList(), ys.Select(y => Math.Log(y)).ToList());

    /// <summary>Two-sided 95 % Student t critical value.</summary>
    /// <param name="df">Degrees of freedom.</param>
    /// <returns>t<sub>0.975, df</sub>.</returns>
    private static double TCritical95(int df) => df switch
    {
        1 => 12.706, 2 => 4.303, 3 => 3.182, 4 => 2.776, 5 => 2.571, 6 => 2.447, 7 => 2.365, 8 => 2.306,
        9 => 2.262, 10 => 2.228, 11 => 2.201, 12 => 2.179, 13 => 2.160, 14 => 2.145, 15 => 2.131,
        16 => 2.120, 17 => 2.110, 18 => 2.101, 19 => 2.093, 20 => 2.086, <= 25 => 2.060, <= 30 => 2.042,
        <= 40 => 2.021, <= 60 => 2.000, <= 120 => 1.980, _ => 1.960,
    };
}
