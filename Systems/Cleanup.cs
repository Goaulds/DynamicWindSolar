using System;
using System.Collections.Generic;

namespace DynamicWindSolar.Systems
{
    internal sealed class Cleanup
    {
        private List<(string Step, Exception Error, Action<Exception> OnFailure)> m_Failures;

        internal void Run(string step, Action restore, Action<Exception> onFailure = null)
        {
            try
            {
                restore();
            }
            catch (Exception e)
            {
                Record(step, e, onFailure);
            }
        }

        internal void Record(string step, Exception error, Action<Exception> onFailure = null)
        {
            m_Failures ??= new List<(string, Exception, Action<Exception>)>();
            m_Failures.Add((step, error, onFailure));
        }

        internal void Report(string operation)
        {
            if (m_Failures == null)
                return;

            foreach (var (step, error, onFailure) in m_Failures)
            {
                try
                {
                    if (onFailure == null)
                        Mod.Log.Warn($"{operation} could not finish {step}: {error.GetType().Name}");
                    else
                        onFailure(error);
                }
                catch (Exception)
                {
                    // A failed log or notice must not interrupt saving or the other reports.
                }
            }
        }
    }
}
