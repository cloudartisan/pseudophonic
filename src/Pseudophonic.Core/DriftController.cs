namespace Pseudophonic.Core;

/// <summary>
/// Keeps one output's buffered delay on target by nudging its resampling ratio. The capture device and each
/// output device run from their own crystals, typically tens to a few hundred parts per million apart, so
/// without this every buffer would slowly fill or drain.
/// </summary>
/// <remarks>
/// <para>
/// The buffer integrates the rate difference, so with a PI controller the loop is second order:
/// <c>e'' + Kp e' + Ki e = 0</c>, where <c>e</c> is the delay error in seconds. Choosing
/// <c>Kp = 2 w</c> and <c>Ki = w^2</c> makes it critically damped with natural frequency <c>w</c>:
/// it settles in a few multiples of <c>1 / w</c> seconds without overshoot or ringing.
/// </para>
/// <para>
/// The error is smoothed before use, because individual measurements carry a millisecond or so of callback
/// timing jitter, and a small deadband stops the ratio twitching in response to what is left. The integral
/// term ends up holding the clock offset itself, which is what <see cref="EstimatedDriftPpm"/> reports.
/// </para>
/// </remarks>
public sealed class DriftController
{
    /// <summary>Default natural frequency in radians per second. The loop's time constant is its reciprocal, 4 s.</summary>
    public const double DefaultNaturalFrequency = 0.25;

    /// <summary>Default time constant of the smoothing applied to the measured error, in seconds.</summary>
    public const double DefaultSmoothingSeconds = 0.5;

    /// <summary>Default deadband: errors smaller than this (50 microseconds) are left alone.</summary>
    public const double DefaultDeadbandSeconds = 50e-6;

    private readonly double _kp;
    private readonly double _ki;
    private readonly double _smoothingSeconds;
    private readonly double _deadbandSeconds;
    private readonly double _maxAdjust;
    private double _smoothedError;
    private double _integral;
    private bool _hasError;

    /// <param name="maxRateAdjust">Largest correction, as a fraction of the nominal rate (0.005 is half a percent).</param>
    /// <param name="naturalFrequency">Loop natural frequency in radians per second. Lower is gentler and slower.</param>
    /// <param name="smoothingSeconds">Time constant of the error smoothing. Must stay well below 1 / naturalFrequency.</param>
    /// <param name="deadbandSeconds">Half-width of the band of error that is ignored.</param>
    public DriftController(
        double maxRateAdjust,
        double naturalFrequency = DefaultNaturalFrequency,
        double smoothingSeconds = DefaultSmoothingSeconds,
        double deadbandSeconds = DefaultDeadbandSeconds)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(naturalFrequency);
        ArgumentOutOfRangeException.ThrowIfNegative(smoothingSeconds);
        ArgumentOutOfRangeException.ThrowIfNegative(deadbandSeconds);
        _maxAdjust = Math.Clamp(double.IsFinite(maxRateAdjust) ? maxRateAdjust : 0, 0, 0.1);
        _kp = 2 * naturalFrequency;
        _ki = naturalFrequency * naturalFrequency;
        _smoothingSeconds = smoothingSeconds;
        _deadbandSeconds = deadbandSeconds;
    }

    /// <summary>Current ratio: above 1 plays the buffer out faster than nominal, below 1 slower.</summary>
    public double RateRatio { get; private set; } = 1;

    /// <summary>
    /// How fast the source clock runs relative to this output's clock, in parts per million, as learnt so far.
    /// Positive means the source is the faster of the two.
    /// </summary>
    public double EstimatedDriftPpm => _integral * 1e6;

    /// <summary>The smoothed delay error in seconds. Positive means more is buffered than the target.</summary>
    public double SmoothedErrorSeconds => _smoothedError;

    /// <summary>Feed one measurement and get the ratio to use until the next one.</summary>
    /// <param name="errorSeconds">Buffered delay minus target delay.</param>
    /// <param name="elapsedSeconds">Time since the previous measurement, by the output's own sample count.</param>
    public double Update(double errorSeconds, double elapsedSeconds)
    {
        if (!double.IsFinite(errorSeconds) || !(elapsedSeconds > 0))
        {
            return RateRatio;
        }

        if (!_hasError)
        {
            _smoothedError = errorSeconds;
            _hasError = true;
        }
        else
        {
            double alpha = _smoothingSeconds > 0 ? 1 - Math.Exp(-elapsedSeconds / _smoothingSeconds) : 1;
            _smoothedError += alpha * (errorSeconds - _smoothedError);
        }

        // Deadband with no step at its edges: the error is pulled towards zero by the band's half-width.
        double error = Math.Abs(_smoothedError) <= _deadbandSeconds
            ? 0
            : _smoothedError - (Math.Sign(_smoothedError) * _deadbandSeconds);

        double proportional = _kp * error;
        double integral = _integral + (_ki * error * elapsedSeconds);

        // Stop the integral winding up while the output is pinned at a limit in the same direction.
        bool saturatedHigh = _integral + proportional >= _maxAdjust && error > 0;
        bool saturatedLow = _integral + proportional <= -_maxAdjust && error < 0;
        if (!saturatedHigh && !saturatedLow)
        {
            _integral = Math.Clamp(integral, -_maxAdjust, _maxAdjust);
        }

        RateRatio = 1 + Math.Clamp(proportional + _integral, -_maxAdjust, _maxAdjust);
        return RateRatio;
    }

    /// <summary>
    /// Forget the smoothed error, for use after the buffer has been deliberately re-aligned. The learnt drift is
    /// kept, because the clocks have not changed.
    /// </summary>
    public void Realign()
    {
        _hasError = false;
        _smoothedError = 0;
        RateRatio = 1 + _integral;
    }

    /// <summary>Forget everything, including the learnt drift.</summary>
    public void Reset()
    {
        _integral = 0;
        Realign();
    }
}
