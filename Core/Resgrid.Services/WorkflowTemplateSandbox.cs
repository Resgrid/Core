using System;
using System.Threading;
using Resgrid.Config;
using Scriban;

namespace Resgrid.Services
{
	/// <summary>
	/// The limits every workflow template render runs under (worker, protected release, and the designer's preview in the web
	/// apps). A department writes these templates, so a render must not be able to hold a thread, grow memory without bound, or
	/// read files: the loop, recursion and string limits bound the work, the deadline bounds the time (the loop limit does not
	/// count function calls), and no template loader is set, so <c>include</c> cannot read anything.
	/// </summary>
	public static class WorkflowTemplateSandbox
	{
		/// <summary>A render context with the workflow limits; the caller adds its globals.</summary>
		public static TemplateContext CreateContext(bool enableRelaxedTargetAccess, CancellationToken deadline)
		{
			return new TemplateContext
			{
				LoopLimit                 = WorkflowConfig.ScribanLoopLimit,
				LoopLimitQueryable        = WorkflowConfig.ScribanLoopLimit,
				RecursiveLimit            = WorkflowConfig.ScribanRecursionLimit,
				LimitToString             = WorkflowConfig.ScribanStringLimit,
				RegexTimeOut              = TimeSpan.FromSeconds(1),
				StrictVariables           = false,
				EnableRelaxedTargetAccess = enableRelaxedTargetAccess,
				TemplateLoader            = null,
				CancellationToken         = deadline
			};
		}

		/// <summary>
		/// A render context with the workflow limits and its own deadline, for a single render whose caller has no scope to
		/// dispose a token source in. The deadline's timer releases itself when it fires.
		/// </summary>
		public static TemplateContext CreateTimedContext(bool enableRelaxedTargetAccess)
		{
			var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(1, WorkflowConfig.ScribanRenderTimeoutSeconds)));
			return CreateContext(enableRelaxedTargetAccess, deadline.Token);
		}

		/// <summary>
		/// A token that cancels when <paramref name="cancellationToken"/> does or after
		/// <see cref="WorkflowConfig.ScribanRenderTimeoutSeconds"/>, whichever comes first. Dispose it after the render.
		/// </summary>
		public static CancellationTokenSource StartDeadline(CancellationToken cancellationToken = default)
		{
			var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			source.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, WorkflowConfig.ScribanRenderTimeoutSeconds)));
			return source;
		}
	}
}
