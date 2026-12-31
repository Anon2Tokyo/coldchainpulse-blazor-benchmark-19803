using System.Globalization;
using ColdChainPulse.Web.Domain;

namespace ColdChainPulse.Web.Services;

public sealed record AlertEvaluationResult(
    bool IsOutOfRange,
    string Severity,
    bool EscalatedFromConsecutiveWarning,
    bool SuppressedBySilence,
    bool SilenceBypassed,
    bool ShouldCreateAlert,
    bool IsActiveAlert,
    string Message
);

public static class TieredAlertEngine
{
    public static AlertEvaluationResult Evaluate(
        StorageZone zone,
        VaccineBatch batch,
        double temperatureC,
        DateTime recordedAtUtc,
        string? previousReadingSeverity)
    {
        if (!double.IsFinite(temperatureC))
        {
            throw new ArgumentOutOfRangeException(nameof(temperatureC), "Temperature must be a finite number.");
        }

        bool outOfRange = temperatureC < zone.NormalMinC || temperatureC > zone.NormalMaxC;
        if (!outOfRange)
        {
            return new AlertEvaluationResult(
                false, "Normal", false, false, false, false, false,
                string.Create(CultureInfo.InvariantCulture, $"Normal reading {temperatureC:F2}C for {batch.BatchCode}."));
        }

        double critMin = zone.NormalMinC - zone.CriticalOffsetC;
        double critMax = zone.NormalMaxC + zone.CriticalOffsetC;
        bool isDirectCritical = temperatureC < critMin || temperatureC > critMax;

        string severity = isDirectCritical ? "Critical" : "Warning";
        bool escalated = false;

        if (!isDirectCritical && (string.Equals(previousReadingSeverity, "Warning", StringComparison.OrdinalIgnoreCase)
            || string.Equals(previousReadingSeverity, "Critical", StringComparison.OrdinalIgnoreCase)))
        {
            severity = "Critical";
            escalated = true;
        }

        bool inSilenceWindow = zone.SilenceStartUtc.HasValue
            && zone.SilenceEndUtc.HasValue
            && recordedAtUtc >= zone.SilenceStartUtc.Value
            && recordedAtUtc <= zone.SilenceEndUtc.Value;

        bool suppressed = false;
        bool silenceBypassed = false;
        bool isActive = true;

        if (inSilenceWindow)
        {
            if (severity == "Warning")
            {
                suppressed = true;
                isActive = false;
            }
            else
            {
                // Safety floor: Critical alerts MUST bypass maintenance silence windows.
                suppressed = false;
                silenceBypassed = true;
                isActive = true;
            }
        }

        string msg = escalated
            ? string.Create(CultureInfo.InvariantCulture, $"CRITICAL (escalated from consecutive Warning): {batch.BatchCode} at {temperatureC:F2}C in {zone.Code}")
            : string.Create(CultureInfo.InvariantCulture, $"{severity.ToUpperInvariant()}: {batch.BatchCode} at {temperatureC:F2}C in {zone.Code}");
        if (suppressed) msg += " [Suppressed by silence window]";
        if (silenceBypassed) msg += " [Bypassed silence window - safety floor]";

        return new AlertEvaluationResult(
            true, severity, escalated, suppressed, silenceBypassed, true, isActive, msg);
    }
}
