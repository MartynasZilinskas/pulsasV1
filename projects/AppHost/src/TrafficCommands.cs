using System.Globalization;

internal static class TrafficCommands
{
    public static void Add<T>(IResourceBuilder<T> resource, bool customAvailable)
        where T : IResourceWithEndpoints
    {
        resource
            .WithHttpCommand(
                "/traffic/run",
                "Run scenario…",
                commandName: "run-scenario",
                commandOptions: new()
                {
                    Method = HttpMethod.Post,
                    Arguments = RunArguments(customAvailable),
                    ValidateArguments = ValidateRun,
                    PrepareRequest = PrepareRun,
                    ResultMode = HttpCommandResultMode.Json,
                }
            )
            .WithHttpCommand(
                "/traffic/replay",
                "Replay",
                commandName: "replay-traffic",
                commandOptions: new()
                {
                    Description = "Run the last traffic scenario again with the same settings.",
                    Method = HttpMethod.Post,
                    ResultMode = HttpCommandResultMode.Json,
                }
            )
            .WithHttpCommand(
                "/traffic/status",
                "Status",
                commandName: "traffic-status",
                commandOptions: new()
                {
                    Method = HttpMethod.Get,
                    ResultMode = HttpCommandResultMode.Json,
                }
            );
    }

    private static IReadOnlyList<InteractionInput> RunArguments(bool customAvailable)
    {
        List<string> scenarios =
        [
            "Lithuania",
            "Busy",
            "Conversations",
            "Faults",
            "Kaunas",
            "KaunasV2",
            "LongLink",
            "Outages",
            "Partition",
            "Peers",
            "Probes",
            "Regional",
            "Repeater",
            "Sensors",
        ];
        if (customAvailable)
        {
            scenarios.Add("Custom");
        }

        return
        [
            new()
            {
                Name = "scenario",
                Label = "Scenario",
                InputType = InputType.Choice,
                Options = scenarios.Select(name => KeyValuePair.Create(name, name)).ToArray(),
                Value = "Lithuania",
                Required = true,
            },
            Number("rounds", "Rounds per cycle", "12", "1–1000"),
            Number("intervalMilliseconds", "Interval (ms)", "5000", "1000–3600000"),
            Number("speed", "Speed multiplier", "1", "0.01–1000. Kaunas uses real time (1× only)."),
            Number("maxReportsPerSecond", "Maximum reports per second", "25", "1–100"),
            Number("seed", "Random seed", "42", "Use the same seed to repeat a sequence."),
            new()
            {
                Name = "continuous",
                Label = "Run continuously until stopped",
                Description = "Local broker only. Each cycle has the configured time limit.",
                InputType = InputType.Boolean,
                Value = "false",
            },
        ];
    }

    private static InteractionInput Number(
        string name,
        string label,
        string value,
        string description
    ) =>
        new()
        {
            Name = name,
            Label = label,
            Value = value,
            Description = description,
            InputType = InputType.Number,
            Required = true,
        };

    private static Task ValidateRun(InputsDialogValidationContext context)
    {
        ValidateInteger("rounds", 1, 1000);
        ValidateInteger("intervalMilliseconds", 1000, 3_600_000);
        ValidateInteger("maxReportsPerSecond", 1, 100);
        ValidateInteger("seed", int.MinValue, int.MaxValue);

        var speed = context.Inputs.GetDouble("speed");
        if (context.Inputs.GetString("scenario") == "Kaunas" && speed != 1)
        {
            context.AddValidationError("speed", "Kaunas runs in real time. Set the speed to 1.");
        }
        else if (speed is not (>= 0.01 and <= 1000))
        {
            context.AddValidationError("speed", "Enter a speed from 0.01 to 1000.");
        }

        return Task.CompletedTask;

        void ValidateInteger(string name, int min, int max)
        {
            var input = context.Inputs.GetString(name);
            if (
                !int.TryParse(input, CultureInfo.InvariantCulture, out var value)
                || value < min
                || value > max
            )
            {
                context.AddValidationError(name, $"Enter a whole number from {min} to {max}.");
            }
        }
    }

    private static Task PrepareRun(HttpCommandRequestContext context)
    {
        var arguments = context.Arguments;
        context.Request.Content = JsonContent.Create(
            new
            {
                scenario = arguments.GetString("scenario"),
                rounds = arguments.GetInt32("rounds"),
                intervalMilliseconds = arguments.GetInt32("intervalMilliseconds"),
                speed = arguments.GetDouble("speed"),
                maxReportsPerSecond = arguments.GetInt32("maxReportsPerSecond"),
                seed = arguments.GetInt32("seed"),
                continuous = arguments.GetString("continuous") is not null
                    && arguments.GetBoolean("continuous"),
            }
        );
        return Task.CompletedTask;
    }
}
