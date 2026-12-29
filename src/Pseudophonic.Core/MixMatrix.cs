namespace Pseudophonic.Core;

/// <summary>One loudspeaker of one output device and where the listener hears it.</summary>
/// <param name="OutputIndex">Index of the device in the list given to the builder.</param>
/// <param name="Channel">Channel of that device (0 is left on a stereo device).</param>
/// <param name="AzimuthDegrees">Direction, in the same convention as <see cref="OutputSpec.AzimuthDegrees"/>. NaN for a channel that is never fed.</param>
/// <param name="IsSurround">True when the device sits to the side of or behind the listener.</param>
public readonly record struct SpeakerPosition(int OutputIndex, int Channel, double AzimuthDegrees, bool IsSurround)
{
    /// <summary>False for the third and later channels of a device, which the engine leaves silent.</summary>
    public bool IsPlaced => !double.IsNaN(AzimuthDegrees);
}

/// <summary>
/// Gains from every source channel to every output loudspeaker. Speakers are numbered device by device,
/// channel by channel, so device <c>i</c> channel <c>c</c> is row <see cref="SpeakerIndex"/>(i, c).
/// </summary>
public sealed class MixMatrix
{
    private readonly float[] _gains;
    private readonly int[] _outputOffsets;

    internal MixMatrix(float[] gains, int sourceChannelCount, IReadOnlyList<SpeakerPosition> speakers, int[] outputOffsets)
    {
        _gains = gains;
        _outputOffsets = outputOffsets;
        SourceChannelCount = sourceChannelCount;
        Speakers = speakers;
    }

    public int SpeakerCount => Speakers.Count;

    public int SourceChannelCount { get; }

    public int OutputCount => _outputOffsets.Length;

    public IReadOnlyList<SpeakerPosition> Speakers { get; }

    /// <summary>Linear gain from a source channel to an output loudspeaker.</summary>
    public float this[int speaker, int sourceChannel]
    {
        get
        {
            ArgumentOutOfRangeException.ThrowIfNegative(sourceChannel);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(sourceChannel, SourceChannelCount);
            return _gains[(speaker * SourceChannelCount) + sourceChannel];
        }
    }

    /// <summary>Row of the matrix for the given device channel.</summary>
    public int SpeakerIndex(int outputIndex, int channel) => _outputOffsets[outputIndex] + channel;

    /// <summary>Sum of squared gains for one source channel over all speakers: the acoustic power it is played at.</summary>
    public double ChannelPower(int sourceChannel)
    {
        double power = 0;
        for (int speaker = 0; speaker < SpeakerCount; speaker++)
        {
            double gain = this[speaker, sourceChannel];
            power += gain * gain;
        }

        return power;
    }

    /// <summary>Power one source channel puts into one device, summed over that device's channels.</summary>
    public double OutputPower(int outputIndex, int sourceChannel)
    {
        int end = outputIndex + 1 < _outputOffsets.Length ? _outputOffsets[outputIndex + 1] : SpeakerCount;
        double power = 0;
        for (int speaker = _outputOffsets[outputIndex]; speaker < end; speaker++)
        {
            double gain = this[speaker, sourceChannel];
            power += gain * gain;
        }

        return power;
    }

    /// <summary>The gains for one device, laid out [channel * SourceChannelCount + sourceChannel], for the engine's mixing loop.</summary>
    internal float[] CopyOutputRows(int outputIndex, int channels)
    {
        var rows = new float[channels * SourceChannelCount];
        Array.Copy(_gains, _outputOffsets[outputIndex] * SourceChannelCount, rows, 0, rows.Length);
        return rows;
    }
}

/// <summary>
/// Works out how loud each source channel should be on each output loudspeaker.
/// </summary>
/// <remarks>
/// <para>
/// A game mixes for speakers placed all round the listener (front pair at +/-30 degrees, surrounds at
/// +/-110). A row of monitors covers a much narrower arc, all in front, so source directions are not
/// used as they stand. Devices within 60 degrees of straight ahead form the front arc, and:
/// </para>
/// <list type="bullet">
/// <item>The front stage (FL, FC, FR) is placed at -30, 0 and +30 degrees when the arc is wide enough to hold
/// it, and is squeezed to exactly fill the arc when it is not. So with up to three monitors FL lands on the
/// leftmost device, and with more the outermost devices are left for the surround channels.</item>
/// <item>Surround channels go to the outermost front speaker on their side. If some device really is beside or
/// behind the listener (more than 60 degrees round), they are panned by true angle between that device and
/// the end of the front arc instead.</item>
/// <item>A plain stereo source can be spread over the whole arc (see <see cref="EngineOptions.UpmixStereo"/>).</item>
/// <item>LFE is shared equally by every speaker.</item>
/// </list>
/// <para>
/// Placement between speakers is constant-power pairwise panning, so each source channel is reproduced at
/// unit power however many devices there are, before <see cref="OutputSpec.GainDb"/> is applied.
/// </para>
/// </remarks>
public static class MixMatrixBuilder
{
    /// <summary>Devices further round than this from straight ahead count as surround devices.</summary>
    public const double FrontLimitDegrees = 60;

    /// <summary>Half-width of the front stage in the source's own terms: FL and FR sit at -/+ this angle.</summary>
    public const double FrontStageHalfWidthDegrees = 30;

    // Speaker values Windows defines but the contract does not name. A legacy 7.1 mask uses them.
    private const Speaker FrontLeftOfCentre = (Speaker)0x40;
    private const Speaker FrontRightOfCentre = (Speaker)0x80;

    // Exponent of the stereo upmix pan law. 1 would be the classic sine/cosine law (strong centre, but a
    // hard-left sound leaks a long way right); 2 keeps hard-panned sounds tighter but gives a centred sound
    // no emphasis in the middle. 1.5 sits between the two.
    private const double UpmixExponent = 1.5;

    // When two neighbouring speakers on the ring are more than half a turn apart no phantom image can form
    // between them, so the pan snaps to the nearer one, crossing over within this many degrees of the midpoint.
    private const double WideGapCrossoverDegrees = 20;

    public static MixMatrix Build(SourceFormat source, IReadOnlyList<OutputSpec> outputs, EngineOptions options)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(outputs);
        ArgumentNullException.ThrowIfNull(options);

        int sourceCount = source.Channels.Count;
        var speakers = new List<SpeakerPosition>();
        var offsets = new int[outputs.Count];
        for (int i = 0; i < outputs.Count; i++)
        {
            OutputSpec output = outputs[i];
            if (output.Channels < 1)
            {
                throw new ArgumentException($"Output '{output.Id}' must have at least one channel.", nameof(outputs));
            }

            offsets[i] = speakers.Count;
            double centre = WrapDegrees(output.AzimuthDegrees);
            bool surround = Math.Abs(centre) > FrontLimitDegrees;
            double halfWidth = output.Channels >= 2 ? Math.Clamp(output.WidthDegrees, 0, 180) / 2 : 0;
            for (int channel = 0; channel < output.Channels; channel++)
            {
                double azimuth = channel switch
                {
                    0 => centre - halfWidth,
                    1 => centre + halfWidth,
                    _ => double.NaN,
                };
                speakers.Add(new SpeakerPosition(i, channel, azimuth, surround));
            }
        }

        var gains = new float[speakers.Count * sourceCount];
        var layout = new Layout(speakers, Math.Clamp(options.Spread, 0, 1));
        if (layout.Placed.Length > 0)
        {
            bool upmix = options.UpmixStereo && IsPlainStereo(source) && layout.Front.Length > 0;
            bool hasSide = source.Channels.Contains(Speaker.SideLeft) || source.Channels.Contains(Speaker.SideRight);
            bool hasBack = source.Channels.Contains(Speaker.BackLeft) || source.Channels.Contains(Speaker.BackRight);
            bool sevenOne = hasSide && hasBack;
            var power = new double[speakers.Count];
            for (int s = 0; s < sourceCount; s++)
            {
                Array.Clear(power);
                Speaker channel = source.Channels[s];
                if (channel == Speaker.Lfe)
                {
                    double share = Math.Pow(10, options.LfeGainDb / 10) / layout.Placed.Length;
                    foreach (int speaker in layout.Placed)
                    {
                        power[speaker] = share;
                    }
                }
                else if (upmix)
                {
                    layout.UpmixStereo(channel == Speaker.FrontLeft, power);
                }
                else
                {
                    layout.Place(channel, sevenOne, power);
                }

                for (int speaker = 0; speaker < speakers.Count; speaker++)
                {
                    double outputGain = Math.Pow(10, outputs[speakers[speaker].OutputIndex].GainDb / 20);
                    gains[(speaker * sourceCount) + s] = (float)(Math.Sqrt(power[speaker]) * outputGain);
                }
            }
        }

        return new MixMatrix(gains, sourceCount, speakers, offsets);
    }

    /// <summary>Wrap an angle into the range -180 (exclusive) to +180 (inclusive).</summary>
    public static double WrapDegrees(double degrees)
    {
        if (!double.IsFinite(degrees))
        {
            return 0;
        }

        double wrapped = Math.IEEERemainder(degrees, 360);
        return wrapped <= -180 ? wrapped + 360 : wrapped;
    }

    private static bool IsPlainStereo(SourceFormat source)
    {
        bool left = false, right = false;
        foreach (Speaker channel in source.Channels)
        {
            switch (channel)
            {
                case Speaker.FrontLeft:
                    left = true;
                    break;
                case Speaker.FrontRight:
                    right = true;
                    break;
                case Speaker.Lfe:
                case SourceFormats.Unassigned:
                    break;
                default:
                    return false;
            }
        }

        return left && right;
    }

    /// <summary>The speaker geometry, and the panning rules that work on it. All results are powers that sum to one.</summary>
    private sealed class Layout
    {
        private readonly IReadOnlyList<SpeakerPosition> _speakers;
        private readonly double _spread;
        private readonly double _left;
        private readonly double _right;
        private readonly double _stageCentre;
        private readonly double _stageHalfWidth;
        private readonly int[] _ring;
        private readonly bool _hasSurroundDevices;

        public Layout(IReadOnlyList<SpeakerPosition> speakers, double spread)
        {
            _speakers = speakers;
            _spread = spread;
            Placed = Indices(speakers, p => p.IsPlaced);
            Front = Indices(speakers, p => p.IsPlaced && !p.IsSurround);
            int[] surround = Indices(speakers, p => p.IsPlaced && p.IsSurround);
            _hasSurroundDevices = surround.Length > 0;
            if (Front.Length == 0)
            {
                // Nothing in front at all: every channel is panned round the ring by its true angle.
                _ring = SortRing(surround);
                return;
            }

            Array.Sort(Front, (a, b) => speakers[a].AzimuthDegrees.CompareTo(speakers[b].AzimuthDegrees));
            _left = speakers[Front[0]].AzimuthDegrees;
            _right = speakers[Front[^1]].AzimuthDegrees;

            // The front stage is +/-30 degrees about straight ahead when that fits inside the arc. A narrower
            // arc is filled exactly, and an arc that is off to one side pulls the stage across with it.
            double half = Math.Min(FrontStageHalfWidthDegrees, (_right - _left) / 2);
            double lowest = _left + half;
            _stageCentre = Math.Clamp(0, lowest, Math.Max(lowest, _right - half));
            _stageHalfWidth = half;

            // Surround channels are panned round a ring made of the real surround speakers plus the two ends
            // of the front arc, which stand in for "as far round as the front speakers go".
            var ring = new List<int>(surround) { Front[0] };
            if (Front.Length > 1)
            {
                ring.Add(Front[^1]);
            }

            _ring = SortRing([.. ring]);
        }

        /// <summary>Speakers that have a position, in matrix order.</summary>
        public int[] Placed { get; }

        /// <summary>Front-arc speakers, sorted left to right.</summary>
        public int[] Front { get; }

        public void Place(Speaker channel, bool sevenOne, double[] power)
        {
            // In 5.1 the one surround pair sits at +/-110 whichever names the mask gives it. In 7.1 the side
            // pair is at +/-90 and the back pair at +/-150.
            double side = sevenOne ? 90 : 110;
            double back = sevenOne ? 150 : 110;
            if (Front.Length == 0)
            {
                double? angle = channel switch
                {
                    Speaker.FrontLeft => -FrontStageHalfWidthDegrees,
                    Speaker.FrontRight => FrontStageHalfWidthDegrees,
                    Speaker.FrontCentre => 0,
                    FrontLeftOfCentre => -FrontStageHalfWidthDegrees / 2,
                    FrontRightOfCentre => FrontStageHalfWidthDegrees / 2,
                    Speaker.SideLeft => -side,
                    Speaker.SideRight => side,
                    Speaker.BackLeft => -back,
                    Speaker.BackRight => back,
                    Speaker.BackCentre => 180,
                    _ => null,
                };
                if (angle is double a)
                {
                    PanRing(a, 1, power);
                }

                return;
            }

            switch (channel)
            {
                case Speaker.FrontLeft:
                    PanFront(_stageCentre - _stageHalfWidth, 1, power);
                    break;
                case Speaker.FrontRight:
                    PanFront(_stageCentre + _stageHalfWidth, 1, power);
                    break;
                case Speaker.FrontCentre:
                    PanFront(_stageCentre, 1, power);
                    break;
                case FrontLeftOfCentre:
                    PanFront(_stageCentre - (_stageHalfWidth / 2), 1, power);
                    break;
                case FrontRightOfCentre:
                    PanFront(_stageCentre + (_stageHalfWidth / 2), 1, power);
                    break;
                case Speaker.SideLeft:
                    PlaceSurround(-side, power);
                    break;
                case Speaker.SideRight:
                    PlaceSurround(side, power);
                    break;
                case Speaker.BackLeft:
                    PlaceSurround(-back, power);
                    break;
                case Speaker.BackRight:
                    PlaceSurround(back, power);
                    break;
                case Speaker.BackCentre:
                    PlaceSurround(180, power);
                    break;
                default:
                    // Unassigned or unknown position: not routed.
                    break;
            }
        }

        /// <summary>
        /// Spread a stereo channel over the front arc. Each speaker is treated as a pan position between
        /// hard left and hard right and fed the amount of L and R a pan pot at that position would pass,
        /// so the leftmost speaker plays L, the rightmost R, and those between a blend that is strongest
        /// for sounds the source has in both channels. The gains are then scaled to unit total power.
        /// </summary>
        public void UpmixStereo(bool isLeft, double[] power)
        {
            double mid = (_left + _right) / 2;
            double half = (_right - _left) / 2;

            // A little more spread lowers the exponent towards the plain sine/cosine law.
            double exponent = UpmixExponent - (0.5 * _spread);
            double total = 0;
            foreach (int speaker in Front)
            {
                double x = half > 0 ? Math.Clamp((_speakers[speaker].AzimuthDegrees - mid) / half, -1, 1) : 0;
                double theta = (x + 1) * Math.PI / 4;
                double amplitude = Math.Pow(isLeft ? Math.Cos(theta) : Math.Sin(theta), exponent);
                if (amplitude < 1e-9)
                {
                    amplitude = 0;
                }

                power[speaker] = amplitude * amplitude;
                total += power[speaker];
            }

            foreach (int speaker in Front)
            {
                power[speaker] /= total;
            }
        }

        private void PlaceSurround(double trueAngle, double[] power)
        {
            if (_hasSurroundDevices)
            {
                PanRing(trueAngle, 1, power);
            }
            else if (Math.Abs(trueAngle) >= 179.5)
            {
                // Directly behind, with nothing behind to play it: share it between the two ends.
                PanFront(_left, 0.5, power);
                PanFront(_right, 0.5, power);
            }
            else
            {
                PanFront(trueAngle < 0 ? _left : _right, 1, power);
            }
        }

        /// <summary>Constant-power pan between the two front speakers either side of <paramref name="target"/>.</summary>
        private void PanFront(double target, double weight, double[] power)
        {
            target = Math.Clamp(target, _left, _right);
            double pairWeight = weight * (1 - _spread);
            int upper = 1;
            while (upper < Front.Length - 1 && _speakers[Front[upper]].AzimuthDegrees < target)
            {
                upper++;
            }

            if (Front.Length == 1)
            {
                power[Front[0]] += pairWeight;
            }
            else
            {
                double a = _speakers[Front[upper - 1]].AzimuthDegrees;
                double b = _speakers[Front[upper]].AzimuthDegrees;
                double fraction = b > a ? Math.Clamp((target - a) / (b - a), 0, 1) : 0.5;
                AddPair(Front[upper - 1], Front[upper], fraction, pairWeight, power);
            }

            if (_spread > 0)
            {
                // The wide part: a bell centred on the target, a third of the arc across.
                double sigma = Math.Max(10, (_right - _left) / 3);
                AddBell(Front, target, sigma, weight * _spread, circular: false, power);
            }
        }

        /// <summary>Constant-power pan round the ring, by true angle.</summary>
        private void PanRing(double targetAzimuth, double weight, double[] power)
        {
            double target = ToRing(targetAzimuth);
            double pairWeight = weight * (1 - _spread);
            if (_ring.Length == 1)
            {
                power[_ring[0]] += pairWeight;
            }
            else
            {
                // Find the neighbouring pair (a, b), going clockwise, with the target between them.
                int upper = 0;
                while (upper < _ring.Length && ToRing(_speakers[_ring[upper]].AzimuthDegrees) <= target)
                {
                    upper++;
                }

                int ia = _ring[(upper + _ring.Length - 1) % _ring.Length];
                int ib = _ring[upper % _ring.Length];
                double a = ToRing(_speakers[ia].AzimuthDegrees);
                double b = ToRing(_speakers[ib].AzimuthDegrees);
                double gap = Mod360(b - a);
                if (gap == 0)
                {
                    gap = 360;
                }

                double along = Mod360(target - a);
                double fraction = gap > 180
                    ? Math.Clamp(0.5 + ((along - (gap / 2)) / WideGapCrossoverDegrees), 0, 1)
                    : Math.Clamp(along / gap, 0, 1);
                AddPair(ia, ib, fraction, pairWeight, power);
            }

            if (_spread > 0)
            {
                AddBell(_ring, targetAzimuth, 45, weight * _spread, circular: true, power);
            }
        }

        private static void AddPair(int a, int b, double fraction, double weight, double[] power)
        {
            // cos^2 + sin^2 = 1, so the pair always carries the whole of the weight.
            double cos = Math.Cos(fraction * Math.PI / 2);
            power[a] += weight * cos * cos;
            power[b] += weight * (1 - (cos * cos));
        }

        private void AddBell(int[] candidates, double target, double sigma, double weight, bool circular, double[] power)
        {
            double total = 0;
            Span<double> bell = candidates.Length <= 64 ? stackalloc double[candidates.Length] : new double[candidates.Length];
            for (int i = 0; i < candidates.Length; i++)
            {
                double distance = _speakers[candidates[i]].AzimuthDegrees - target;
                if (circular)
                {
                    distance = WrapDegrees(distance);
                }

                bell[i] = Math.Exp(-(distance * distance) / (sigma * sigma));
                total += bell[i];
            }

            for (int i = 0; i < candidates.Length; i++)
            {
                power[candidates[i]] += weight * bell[i] / total;
            }
        }

        private int[] SortRing(int[] members)
        {
            Array.Sort(members, (a, b) => ToRing(_speakers[a].AzimuthDegrees).CompareTo(ToRing(_speakers[b].AzimuthDegrees)));
            return members;
        }

        private static double ToRing(double azimuth) => Mod360(azimuth);

        private static double Mod360(double degrees)
        {
            double result = degrees % 360;
            return result < 0 ? result + 360 : result;
        }

        private static int[] Indices(IReadOnlyList<SpeakerPosition> speakers, Func<SpeakerPosition, bool> predicate)
        {
            var result = new List<int>();
            for (int i = 0; i < speakers.Count; i++)
            {
                if (predicate(speakers[i]))
                {
                    result.Add(i);
                }
            }

            return [.. result];
        }
    }
}
