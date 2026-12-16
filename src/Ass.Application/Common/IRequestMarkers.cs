using Ass.Domain.Common;

namespace Ass.Application.Common;

/// <summary>Request that changes the workspace; a checkpoint is taken once per agent turn before it runs.</summary>
public interface IMutatingRequest;

/// <summary>Request carrying a shell command that must pass <c>ICommandPolicy</c>.</summary>
public interface IShellCommandRequest { string Command { get; } }

/// <summary>Request that can validate its own arguments cheaply (no I/O).</summary>
public interface IValidatableRequest { Error? Validate(); }
