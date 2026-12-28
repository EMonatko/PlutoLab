namespace PlutoLab.Core;

/// <summary>Derived pulse figures. Times in seconds.</summary>
public sealed record PulseTiming(double PeriodS, double WidthS, double DelayS)
{
    public double PrfHz => PeriodS > 0 ? 1 / PeriodS : 0;
    public double DutyPercent => PeriodS > 0 ? 100 * WidthS / PeriodS : 0;
    public double OffS => PeriodS - WidthS;
    public static double WidthFromDuty(double periodS, double percent) => periodS * percent / 100;
}
