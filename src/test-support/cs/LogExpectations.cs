using System;
using System.Collections.Generic;

namespace Buckminster.Tests;

// The Warn and Error records a test declared it will log, and those it logged undeclared, for the sinks that fail a test on the latter. Unsynchronized: its owner's lock guards it.
internal sealed class LogExpectations
{
    private sealed class Expectation
    {
        public readonly LogLevel Level;
        public readonly Func<LogRecord, bool> Match;
        public readonly string DeclaredAt;
        public bool Met;

        public Expectation(LogLevel level, Func<LogRecord, bool> match, string declaredAt)
        {
            Level = level;
            Match = match;
            DeclaredAt = declaredAt;
        }
    }

    private readonly List<Expectation> expectations = new List<Expectation>();

    // The records that met no expectation.
    public readonly List<LogRecord> Undeclared = new List<LogRecord>();

    // Whether a record of this level fails a test that didn't declare it.
    public static bool Fails(LogLevel level)
    {
        return level == LogLevel.Error || level == LogLevel.Warn;
    }

    public void Add(LogLevel level, Func<LogRecord, bool> match, string file, int line)
    {
        if (!Fails(level))
        {
            throw new ArgumentOutOfRangeException(nameof(level), level, "Expect takes Warn or Error; records below Warn never fail a test, so there is nothing to declare");
        }
        expectations.Add(new Expectation(level, match, $"{file}:{line}"));
    }

    // Whether the record was declared: it meets the first-declared unmet expectation it satisfies, which absorbs no other. One that wasn't joins Undeclared, as does one on which a test's matcher throws, since the code that logged it may catch that.
    public bool Consume(LogRecord record)
    {
        bool declared = false;
        try
        {
            declared = Meets(record);
        }
        finally
        {
            if (!declared)
            {
                Undeclared.Add(record);
            }
        }
        return declared;
    }

    private bool Meets(LogRecord record)
    {
        foreach (Expectation expectation in expectations)
        {
            if (!expectation.Met && expectation.Level == record.Level && expectation.Match(record))
            {
                expectation.Met = true;
                return true;
            }
        }
        return false;
    }

    // A failure message for each expectation no record met, in the order they were declared.
    public List<string> Unmet()
    {
        List<string> messages = new List<string>();
        foreach (Expectation expectation in expectations)
        {
            if (!expectation.Met)
            {
                messages.Add($"no {expectation.Level} record matched the expectation declared at {expectation.DeclaredAt}");
            }
        }
        return messages;
    }
}
