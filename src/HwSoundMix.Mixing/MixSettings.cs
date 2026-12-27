namespace HwSoundMix.Mixing;

public static class MixFormat
{
    public const int SampleRate = 48_000, BlockFrames = 480;
    public const int MaxSources = 16, MaxOutputs = 8;
    public const float MaxGain = 2f;
}

public readonly record struct Route(bool Enabled, float Gain, bool Muted);

public sealed class MixSettings
{
    private readonly Route[] routes;

    public MixSettings(int sources, int outputs)
    {
        if (sources is < 1 or > MixFormat.MaxSources)
            throw new ArgumentOutOfRangeException(nameof(sources));
        if (outputs is < 1 or > MixFormat.MaxOutputs)
            throw new ArgumentOutOfRangeException(nameof(outputs));

        Sources = sources;
        Outputs = outputs;
        AutoReduce = true;
        routes = new Route[sources * outputs];
        Array.Fill(routes, new Route(false, 1f, false));
    }

    private MixSettings(int sources, int outputs, bool autoReduce, Route[] routes)
    {
        Sources = sources;
        Outputs = outputs;
        AutoReduce = autoReduce;
        this.routes = routes;
    }

    public int Sources { get; }
    public int Outputs { get; }
    public bool AutoReduce { get; }

    public Route this[int source, int output]
    {
        get
        {
            ValidateIndices(source, output);
            return routes[source * Outputs + output];
        }
    }

    public MixSettings With(int source, int output, Route route)
    {
        ValidateIndices(source, output);
        if (!float.IsFinite(route.Gain) || route.Gain < 0f || route.Gain > MixFormat.MaxGain)
            throw new ArgumentOutOfRangeException(nameof(route));

        var copy = (Route[])routes.Clone();
        copy[source * Outputs + output] = route;
        return new MixSettings(Sources, Outputs, AutoReduce, copy);
    }

    public MixSettings WithAutoReduce(bool enabled) =>
        new(Sources, Outputs, enabled, routes);

    internal Route GetRouteUnchecked(int source, int output) =>
        routes[source * Outputs + output];

    private void ValidateIndices(int source, int output)
    {
        if ((uint)source >= (uint)Sources)
            throw new ArgumentOutOfRangeException(nameof(source));
        if ((uint)output >= (uint)Outputs)
            throw new ArgumentOutOfRangeException(nameof(output));
    }
}
