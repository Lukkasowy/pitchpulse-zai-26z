namespace PitchPulse.Api.Contracts;

public record SensorResponse(int Id, string Name, int SeriesId, DateTimeOffset CreatedAt);

public record SensorCreatedResponse(int Id, string Name, int SeriesId, DateTimeOffset CreatedAt, string ApiKey)
    : SensorResponse(Id, Name, SeriesId, CreatedAt);
