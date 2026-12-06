using GraphQL;

namespace RevitMCPGraphQL.RevitUtils;

/// <summary>
/// Runs a unit of work inside a Revit transaction on the Revit thread:
///  - warnings are swallowed (a warning dialog would block every later request),
///  - errors roll back and are reported back to the caller with their message,
///  - exceptions are re-thrown as <see cref="ExecutionError"/> so clients see the real reason.
/// </summary>
internal static class RevitTx
{
    public static T Run<T>(Func<Document?> getDoc, string name, Func<Document, T> work)
    {
        return RevitDispatcher.Invoke(() =>
        {
            var doc = getDoc() ?? throw new ExecutionError("No active Revit document. Open a project in Revit first.");
            if (doc.IsReadOnly)
                throw new ExecutionError("The active document is read-only.");
            if (doc.IsModifiable)
                return work(doc); // already inside a transaction

            using var t = new Transaction(doc, "MCP: " + name);
            var preprocessor = new CollectingFailuresPreprocessor();
            var opts = t.GetFailureHandlingOptions();
            opts.SetFailuresPreprocessor(preprocessor);
            opts.SetClearAfterRollback(true);
            opts.SetForcedModalHandling(false);
            t.SetFailureHandlingOptions(opts);

            t.Start();
            T result;
            try
            {
                result = work(doc);
            }
            catch (Exception ex)
            {
                if (t.HasStarted() && !t.HasEnded()) t.RollBack();
                if (ex is ExecutionError) throw;
                throw new ExecutionError($"{name} failed: {ex.Message}", ex);
            }

            var status = t.Commit();
            if (status != TransactionStatus.Committed)
            {
                var why = preprocessor.Errors.Count > 0 ? string.Join("; ", preprocessor.Errors) : status.ToString();
                throw new ExecutionError($"{name} was rolled back by Revit: {why}");
            }
            return result;
        });
    }

    /// <summary>Resolve an element or throw a clear error.</summary>
    public static Element GetElement(Document doc, long id)
    {
        return doc.GetElement(new ElementId(id))
               ?? throw new ExecutionError($"Element {id} not found in document '{doc.Title}'.");
    }

    public static T GetElement<T>(Document doc, long id) where T : Element
    {
        var e = GetElement(doc, id);
        return e as T ?? throw new ExecutionError($"Element {id} is a {e.GetType().Name}, expected {typeof(T).Name}.");
    }

    internal sealed class CollectingFailuresPreprocessor : IFailuresPreprocessor
    {
        public List<string> Errors { get; } = new();

        public FailureProcessingResult PreprocessFailures(FailuresAccessor accessor)
        {
            var hasError = false;
            foreach (var f in accessor.GetFailureMessages())
            {
                if (f.GetSeverity() == FailureSeverity.Warning)
                {
                    accessor.DeleteWarning(f);
                }
                else
                {
                    hasError = true;
                    Errors.Add(f.GetDescriptionText());
                }
            }
            return hasError ? FailureProcessingResult.ProceedWithRollBack : FailureProcessingResult.Continue;
        }
    }
}
