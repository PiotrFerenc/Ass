namespace Ass.Application.Models;

public enum LessonKind { Practice, Antipattern }

/// <summary>One stored lesson (file <c>.ass/lessons/&lt;id&gt;.md</c>): what was learned from earlier work in this repository.</summary>
public sealed record Lesson(
    string Id, string Title, LessonKind Kind, string Situation, string Rule, string? Evidence,
    IReadOnlyList<string> Tags, IReadOnlyList<string> Paths,
    DateTimeOffset Created, DateTimeOffset? LastUsed, int Hits, int Confirmations, bool Retired,
    int Helped = 0, int Misled = 0, bool Shared = false);

/// <summary>A lesson proposed by the reflection step; becomes a <see cref="Lesson"/> only after the user approves it.</summary>
public sealed record LessonDraft(
    string Title, LessonKind Kind, string Situation, string Rule, string? Evidence,
    IReadOnlyList<string> Tags, IReadOnlyList<string> Paths);

/// <summary>Result of saving a draft. <see cref="Merged"/> is true when it was folded into an existing similar lesson.</summary>
public sealed record LessonSaved(Lesson Lesson, bool Merged);

public sealed record LessonMatch(Lesson Lesson, int Score);

/// <summary>How a recalled lesson turned out in a session.</summary>
public enum LessonVerdict { Helped, Misled }

/// <summary>The reflection's judgement of one lesson that was handed to the agent in the session.</summary>
public sealed record LessonRating(string LessonId, LessonVerdict Verdict, string? Note);

/// <summary>What the reflection step proposes: new lessons and verdicts on the recalled ones. Nothing is applied before the user agrees.</summary>
public sealed record LearnProposal(IReadOnlyList<LessonDraft> Drafts, IReadOnlyList<LessonRating> Ratings);

/// <summary>An active lesson that looks worth retiring, with the reasons.</summary>
public sealed record StaleLesson(Lesson Lesson, IReadOnlyList<string> Reasons);
