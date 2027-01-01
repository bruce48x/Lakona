namespace FrameworkBenchmark.Contracts;

public static class HistogramBucketQuantizer
{
    public static long UpperBound(long value, int significantDigits)
    {
        var scale = 1L;
        var threshold = (long)Math.Pow(10, significantDigits);
        var reduced = value;
        while (reduced >= threshold)
        {
            reduced /= 10;
            scale *= 10;
        }

        return checked(((value + scale - 1) / scale) * scale);
    }
}
