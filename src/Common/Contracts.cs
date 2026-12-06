namespace VyshBuild;

public record Identity(string StudentId, string AssignmentId, string? FirstName, string? LastName, string? Patronymic);
public record Artifact(Guid SubmissionId, string FileName, string State, long? Size, string? Sha256);
public record Attempt(Guid SubmissionId, string StudentId, string AssignmentId, DateTime SubmittedAt,
    long RegistrationNumber, string ReportStatus, bool? Success, int? Score);
public record CriterionResult(string Group, string Condition, bool Required, string Observation, int Points, int Maximum, string Explanation);
public record Measurements(bool HasSolution, int Projects, int SourceFiles, long SourceBytes, string ReadmeCategory, string? ReadmePath);
public record BuildReport(Guid SubmissionId, string RuleVersion, DateTimeOffset CompletedAt, bool Success,
    Dictionary<string, int> GroupScores, int RawScore, int Penalty, int Score,
    CriterionResult[] Criteria, Measurements Measurements, List<string> Notes);
public record Summary(Guid SubmissionId, bool Success, int Score);
public record Problem(string Message);
public class Failure(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}
