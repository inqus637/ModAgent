using System;
using System.Collections.Generic;
using System.Net;

namespace ModAgent.Providers
{
    /// <summary>
    /// Configures exponential backoff retries for transient network and HTTP failures.
    /// </summary>
    public sealed class RetryPolicy
    {
        private static readonly object RandomLock = new object();
        private static readonly Random JitterRandom = new Random();

        public int MaxRetries { get; set; } = 3;
        public TimeSpan InitialDelay { get; set; } = TimeSpan.FromMilliseconds(500);
        public double BackoffMultiplier { get; set; } = 2.0;
        public TimeSpan MaxDelay { get; set; } = TimeSpan.FromSeconds(15);
        public bool UseJitter { get; set; } = true;

        public HashSet<int> RetryableStatusCodes { get; } = new HashSet<int>
        {
            408, // Request Timeout
            429, // Too Many Requests
            500, // Internal Server Error
            502, // Bad Gateway
            503, // Service Unavailable
            504  // Gateway Timeout
        };

        public static RetryPolicy None => new RetryPolicy { MaxRetries = 0 };

        public bool IsRetryableStatus(HttpStatusCode statusCode)
        {
            return RetryableStatusCodes.Contains((int)statusCode);
        }

        public TimeSpan ComputeDelay(int retryAttempt, TimeSpan? serverRetryAfter = null)
        {
            if (retryAttempt < 0)
            {
                retryAttempt = 0;
            }

            double baseMs = InitialDelay.TotalMilliseconds * Math.Pow(BackoffMultiplier, retryAttempt);
            if (double.IsNaN(baseMs) || double.IsInfinity(baseMs) || baseMs < 0)
            {
                baseMs = MaxDelay.TotalMilliseconds;
            }

            double cappedMs = Math.Min(baseMs, MaxDelay.TotalMilliseconds);

            if (UseJitter && cappedMs > 0)
            {
                double factor;
                lock (RandomLock)
                {
                    factor = 0.75 + (JitterRandom.NextDouble() * 0.5);
                }

                cappedMs = Math.Min(cappedMs * factor, MaxDelay.TotalMilliseconds);
            }

            var computed = TimeSpan.FromMilliseconds(cappedMs);
            if (serverRetryAfter.HasValue && serverRetryAfter.Value > computed)
            {
                return serverRetryAfter.Value <= MaxDelay ? serverRetryAfter.Value : MaxDelay;
            }

            return computed;
        }
    }
}
