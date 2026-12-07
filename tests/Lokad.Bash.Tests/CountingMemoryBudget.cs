using System.Diagnostics.CodeAnalysis;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Tests;

/// <summary>Counts admission operations across all scopes to detect accounting in record loops.</summary>
internal sealed class CountingMemoryBudget : IMemoryBudget
{
    private readonly IMemoryBudget _budget;
    private readonly Counter _counter;

    public CountingMemoryBudget(IMemoryBudget budget) : this(budget, new Counter()) { }

    private CountingMemoryBudget(IMemoryBudget budget, Counter counter)
    {
        _budget = budget;
        _counter = counter;
    }

    public long AdmissionCalls => Interlocked.Read(ref _counter.Calls);
    public long ReservationCalls => Interlocked.Read(ref _counter.Reservations);
    public long EmptyReservationCalls => Interlocked.Read(ref _counter.EmptyReservations);

    /// <summary>Observes a successful reservation or resize after the budget is updated.</summary>
    public event Action ReservationUpdated
    {
        add => _counter.ReservationUpdated += value;
        remove => _counter.ReservationUpdated -= value;
    }

    public IMemoryScope CreateScope() => new Scope(_budget.CreateScope(), _counter);

    public bool TryReserve(long bytes, [NotNullWhen(true)] out IMemoryReservation? reservation)
    {
        Interlocked.Increment(ref _counter.Calls);
        Interlocked.Increment(ref _counter.Reservations);
        if (bytes == 0)
            Interlocked.Increment(ref _counter.EmptyReservations);
        if (!_budget.TryReserve(bytes, out var admitted))
        {
            reservation = null;
            return false;
        }
        reservation = new Reservation(admitted, _counter);
        _counter.ReservationUpdated?.Invoke();
        return true;
    }

    private sealed class Counter
    {
        public long Calls;
        public long Reservations;
        public long EmptyReservations;
        public Action? ReservationUpdated;
    }

    private sealed class Scope(IMemoryScope scope, Counter counter) : IMemoryScope
    {
        private readonly CountingMemoryBudget _budget = new(scope, counter);
        public IMemoryScope CreateScope() => _budget.CreateScope();
        public bool TryReserve(long bytes, [NotNullWhen(true)] out IMemoryReservation? reservation) =>
            _budget.TryReserve(bytes, out reservation);
        public void Dispose() => scope.Dispose();
    }

    private sealed class Reservation(IMemoryReservation reservation, Counter counter) : IMemoryReservation
    {
        public long Bytes => reservation.Bytes;
        public bool TryResize(long bytes)
        {
            Interlocked.Increment(ref counter.Calls);
            if (!reservation.TryResize(bytes)) return false;
            counter.ReservationUpdated?.Invoke();
            return true;
        }
        public void Dispose() => reservation.Dispose();
    }
}
