using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;

namespace Lokad.Bash.Evaluation;

public sealed partial class Evaluation
{
    /// <summary>Expands and applies an initializer whose destination has already been selected.</summary>
    private async Task<bool> ExpandAndApplyCompoundArrayItemsAsync(
        VariableBinding target, ArrayKind kind, AssignmentOperator operation, IReadOnlyList<CompoundArrayItem> items,
        AssignmentContext context, ScopedEvaluation scope, ScopedEvaluation publicationScope, BindingName sourceName, bool initializeReadonly)
    {
        if (kind == ArrayKind.Associative)
            return await ApplyAssociativeInitializerAsync(target, operation, scope, publicationScope, sourceName,
                initializeReadonly, retainArrayNameref: false, items.Count == 0 ? null
                    : accept => VisitAssociativeInitializerAsync(target.Name, items, scope,
                        AssociativeInitializerPolicy.ForStreaming(context), accept))
                .ConfigureAwait(false);

        using var itemMemory = items.Count == 0 ? null : new MemoryCapacity(Memory.Budget, 0);
        IReadOnlyList<ExpandedArrayItem>? expanded = itemMemory is null ? []
            : await ExpandCompoundArrayItemsAsync(target.Name, items, kind, operation, context, scope, itemMemory)
                .ConfigureAwait(false);
        return expanded != null && await ApplyCompoundArrayItemsAsync(target.Name, operation, kind, expanded,
            scope, publicationScope, target.Owner, sourceName, initializeReadonly,
            retainArrayNameref: false, CompoundItemApplication.AsPrepared).ConfigureAwait(false);
    }

    /// <summary>Expands compound operands against the old binding, before replacement starts.</summary>
    private async Task<List<ExpandedArrayItem>?> ExpandCompoundArrayItemsAsync(
        BindingName name, IReadOnlyList<CompoundArrayItem> items, ArrayKind kind, AssignmentOperator operation,
        AssignmentContext context, ScopedEvaluation scope, MemoryCapacity itemMemory)
    {
        var retainQuotes = context == AssignmentContext.QuotedIndexedDeclaration;
        var expanded = new List<ExpandedArrayItem>();
        if (kind == ArrayKind.Associative)
        {
            if (!await VisitAssociativeInitializerAsync(name, items, scope,
                    AssociativeInitializerPolicy.ForDeferredDeclaration(context, itemMemory), StageItem)
                    .ConfigureAwait(false))
                return null;
        }
        else
        {
            if (!retainQuotes)
                foreach (var item in items)
                    if (!await WordExpansion.CheckWordSyntaxAsync(item.Word, scope, protectSubscript: item.Element != null)
                            .ConfigureAwait(false))
                        return null;

            foreach (var item in items)
            {
                if (!retainQuotes && item.Element == null && scope.CanExpand && GetLiteralWithoutGlob(item.Word) is { } literal)
                {
                    CheckCancellation();
                    AddItem(new ExpandedArrayItem(null, ShellValue.Empty, literal.ToValue(Memory),
                        AssignmentOperator.Replace, PrefixWithElementZero: false));
                    continue;
                }

                // Bash 5.2 brace-generated words lose their indexed-assignment classification.
                var words = retainQuotes ? [item.Word] : WordExpansion.ExpandBraceWords(item.Word, scope);
                if (item.Element is { } element && words.Count == 1 && ReferenceEquals(words[0], item.Word))
                {
                    // Compound selectors remove quotes before arithmetic; direct selectors retain them.
                    var selector = element.Subscript.Length == 0
                        ? ShellValue.Empty
                        : await WordExpansion.ExpandSubscriptAsync(element.Subscript, scope,
                            retainQuotes ? ExpansionPurpose.Scalar : ExpansionPurpose.IndexedCompound,
                            allowLeadingTilde: false).ConfigureAwait(false);
                    if (_state.HasPendingExpansionError)
                        return null;
                    var value = await ExpandValueAsync(element.Value).ConfigureAwait(false);
                    if (_state.HasPendingExpansionError)
                        return null;
                    if (retainQuotes)
                    {
                        selector = QuoteCompoundOperand(selector, escapeLoneApostrophe: false);
                        value = QuoteCompoundOperand(value, escapeLoneApostrophe: false);
                    }
                    AddItem(retainQuotes
                        ? new ExpandedArrayItem(element.Subscript, selector, value,
                            element.Operator, PrefixWithElementZero: false)
                        : ClassifyIndexedItem(element, selector, value));
                }
                else
                {
                    foreach (var word in words)
                    {
                        if (retainQuotes)
                        {
                            var value = await ExpandValueAsync(word).ConfigureAwait(false);
                            if (_state.HasPendingExpansionError)
                                return null;
                            AddItem(new ExpandedArrayItem(null, ShellValue.Empty, QuoteCompoundOperand(value, escapeLoneApostrophe: false),
                                AssignmentOperator.Replace, PrefixWithElementZero: false));
                            continue;
                        }
                        var fields = await WordExpansion.ExpandWithoutBraceAsync(
                            word, scope, allowWordSplitting: true, ExpansionPurpose.Normal, TildeExpansion.Leading)
                            .ConfigureAwait(false);
                        if (_state.HasPendingExpansionError)
                            return null;
                        if (!await AppendExpandedWordsAsync(fields, expanded, itemMemory, scope,
                                static value => new ExpandedArrayItem(null, ShellValue.Empty, value,
                                    AssignmentOperator.Replace, PrefixWithElementZero: false)).ConfigureAwait(false)
                            || _state.HasPendingExpansionError)
                            return null;
                    }
                }
            }
        }

        itemMemory.ReleaseUnusedCapacity();
        return expanded;

        void AddItem(ExpandedArrayItem item)
        {
            Memory.PrepareListCapacity(itemMemory, expanded, 1);
            expanded.Add(item);
        }

        ValueTask<bool> StageItem(ExpandedArrayItem item)
        {
            AddItem(item);
            return ValueTask.FromResult(true);
        }

        Task<ShellValue> ExpandValueAsync(Word word) => WordExpansion.ExpandCompoundValueAsync(word, scope, kind, context);

        ExpandedArrayItem ClassifyIndexedItem(CompoundArrayElement element, ShellValue selector, ShellValue value)
        {
            // Ordinary arithmetic cannot change the item boundaries. Avoid copying its RHS.
            if (selector.Bytes.Span.IndexOfAny("[]'\"\\$`"u8) < 0)
                return new ExpandedArrayItem(
                    element.Subscript, selector, value,
                    element.Operator, PrefixWithElementZero: false);

            // Expansion may expose an earlier closing bracket or turn the assignment into data.
            // Flatten once under the same allowance; never expand or split the resulting RHS again.
            var flattened = FlattenCompoundArrayItem(selector, value, element.Operator);
            var source = ShellSource.FromBytes(flattened.Bytes);
            if (ArraySubscriptScanner.TryScan(new ShellScanContext { SyntaxMemory = Memory.Workspace }, source, 0, out var closing))
            {
                var equals = closing + 1;
                var operation = AssignmentOperator.Replace;
                if (equals < source.Length && source[equals] == (byte)'+')
                {
                    operation = AssignmentOperator.Append;
                    equals++;
                }
                if (equals < source.Length && source[equals] == (byte)'=')
                {
                    var subscript = source.Slice(1, closing - 1);
                    return new ExpandedArrayItem(subscript,
                        subscript.ToValue(), source.Slice(equals + 1).ToValue(), operation, PrefixWithElementZero: false);
                }
            }
            return new ExpandedArrayItem(null, ShellValue.Empty, flattened, AssignmentOperator.Replace,
                PrefixWithElementZero: operation == AssignmentOperator.Append);
        }
    }

    private readonly struct AssociativeInitializerPolicy
    {
        private readonly MemoryCapacity? _spellingMemory;

        private AssociativeInitializerPolicy(AssignmentContext context, bool deferDiagnostics, MemoryCapacity? spellingMemory)
        {
            Context = context;
            DeferDiagnostics = deferDiagnostics;
            _spellingMemory = spellingMemory;
        }

        internal AssignmentContext Context { get; }
        internal bool DeferDiagnostics { get; }
        internal MemoryCapacity SpellingMemory => _spellingMemory
            ?? throw new InvalidOperationException("Deferred associative diagnostics require a spelling owner.");

        internal static AssociativeInitializerPolicy ForStreaming(AssignmentContext context) =>
            new(context, deferDiagnostics: false, spellingMemory: null);

        internal static AssociativeInitializerPolicy ForDeferredDeclaration(AssignmentContext context, MemoryCapacity spellingMemory) =>
            new(context, deferDiagnostics: true, spellingMemory);
    }

    /// <summary>Expands one associative key and its value in initializer order.</summary>
    private async Task<bool> VisitAssociativeInitializerAsync(
        BindingName name, IReadOnlyList<CompoundArrayItem> items, ScopedEvaluation scope,
        AssociativeInitializerPolicy policy, Func<ExpandedArrayItem, ValueTask<bool>> accept)
    {
        var context = policy.Context;
        // Direct assignments also classify malformed bracket words as explicit items.
        var explicitItems = items.Count != 0 && (context == AssignmentContext.Declaration
            ? items[0].Element != null
            : items[0].Word.Parts is [SourceWordPart { Kind: WordPartKind.Unquoted } first, ..]
                && first.Source.AsSpan().StartsWith("["u8));
        for (var index = 0; index < items.Count; index += explicitItems ? 1 : 2)
        {
            CheckCancellation();
            var item = items[index];
            var element = explicitItems ? item.Element : null;
            if (explicitItems && element == null)
            {
                if (!policy.DeferDiagnostics)
                {
                    await ReportExpansionDiagnosticAsync(name.ToValue(), ShellValue.FromText("must use subscript when assigning associative array"))
                        .ConfigureAwait(false);
                }
                else
                {
                    // A declaration preserves the spelling without expanding an unsubscripted item.
                    using var spelling = new ByteMemoryBuilder(0, policy.SpellingMemory);
                    if (!SyntaxRenderer.TryAppendWordDiagnostic(item.Word, spelling, Memory.Budget, _cancellationToken))
                        throw new ByteMemoryBuilder.LimitExceededException();
                    if (!await accept(new ExpandedArrayItem(null, ShellValue.Empty, ShellValue.FromBytes(spelling.DetachSnapshot()),
                            AssignmentOperator.Replace, PrefixWithElementZero: false) { Shape = ExpandedArrayItemShape.UnsubscriptedWord })
                            .ConfigureAwait(false))
                        return false;
                }
                continue;
            }
            var key = element is { } explicitElement
                ? explicitElement.Subscript.IsEmpty ? ShellValue.Empty
                    : await WordExpansion.ExpandAssociativeInitializerKeyAsync(explicitElement.Subscript, scope, context)
                        .ConfigureAwait(false)
                : await ExpandValueAsync(item.Word).ConfigureAwait(false);
            if (_state.HasPendingExpansionError)
                return false;
            if (key.IsEmpty && !policy.DeferDiagnostics)
            {
                await ReportEmptyAssociativeKeyAsync(item.Word, scope).ConfigureAwait(false);
                if (_state.HasPendingExpansionError)
                    return false;
                continue;
            }

            var valueWord = element?.Value ?? (index + 1 < items.Count ? items[index + 1].Word : null);
            var value = valueWord == null ? ShellValue.Empty : await ExpandValueAsync(valueWord).ConfigureAwait(false);
            if (_state.HasPendingExpansionError || !await accept(new ExpandedArrayItem(
                    element?.Subscript ?? ShellSource.FromBytes(key.Bytes), key, value,
                    element?.Operator ?? AssignmentOperator.Replace, PrefixWithElementZero: false)
                {
                    Shape = explicitItems ? ExpandedArrayItemShape.Element
                        : valueWord == null ? ExpandedArrayItemShape.KeyWithoutValue : ExpandedArrayItemShape.Pair
                }).ConfigureAwait(false))
                return false;
        }
        return true;

        Task<ShellValue> ExpandValueAsync(Word word) =>
            WordExpansion.ExpandCompoundValueAsync(word, scope, ArrayKind.Associative, context);

        async Task ReportEmptyAssociativeKeyAsync(Word word, ScopedEvaluation active)
        {
            using var spelling = new ByteMemoryBuilder(0, Memory.Budget);
            if (!SyntaxRenderer.TryAppendWordDiagnostic(word, spelling, Memory.Budget, _cancellationToken))
                throw new ByteMemoryBuilder.LimitExceededException();
            await ReportCompoundIndexFailureAsync([ShellValue.FromBytes(spelling.ToMemory())], aggregate: false, active)
                .ConfigureAwait(false);
        }
    }

    private async Task<bool> ValidateCompoundInitializerCapturesAsync(
        IReadOnlyList<CompoundArrayItem> items, ScopedEvaluation scope)
    {
        var needsValidation = false;
        foreach (var item in items)
        {
            CheckCancellation();
            if (item.Word.HasRejectedCaptureSpelling)
            {
                needsValidation = true;
                break;
            }
        }
        if (!needsValidation)
            return true;

        using var rendered = new ByteMemoryBuilder(0, Memory.Budget);
        AppendCompoundInitializerDisplay(items, rendered);
        using var workspace = new MemoryCapacity(Memory.Budget, 0);
        var source = ShellSource.FromBytes(rendered.ToMemory());
        if (Parser.ReadCompoundInitializerFailure(source, workspace, out var line) is not { } failure)
            return true;

        var status = ReaderSyntaxExitCode(scope);
        SetFatalExpansionError(new ExpansionFailure(ExpansionFailureKind.ReaderSyntax, status)
        {
            UseInheritedPipelineExitAction = UsesInheritedPipelineExitAction(scope)
        });
        _state.LastExitCode = status;
        if (failure.UnexpectedToken is { } token)
            await ReportUnexpectedSyntaxAsync(token, scope.Context.DiagnosticName, SyntaxDiagnosticOrigin.ArrayAssignment,
                line, ReaderErrexitEnabled(scope) ? SyntaxDiagnosticDetail.WithoutSourceLine : SyntaxDiagnosticDetail.Complete)
                .ConfigureAwait(false);
        else
            await ReportSyntaxErrorAsync(failure.Error).ConfigureAwait(false);
        return false;
    }

    private void AppendCompoundInitializerDisplay(IReadOnlyList<CompoundArrayItem> items, ByteMemoryBuilder rendered)
    {
        for (var index = 0; index < items.Count; index++)
        {
            if (index != 0)
                rendered.Append((byte)' ');
            if (!SyntaxRenderer.TryAppendWordDiagnostic(items[index].Word, rendered, Memory.Budget, _cancellationToken))
                throw new ByteMemoryBuilder.LimitExceededException();
        }
    }

    private async ValueTask<ExpansionFailure?> ReportCompoundItemReadDiagnosticsAsync(
        IReadOnlyList<CompoundItemReadDiagnostic> items, ScopedEvaluation scope, int lineOffset)
    {
        var errexit = ReaderErrexitEnabled(scope);
        foreach (var item in items)
        {
            CheckCancellation();
            var fatal = errexit || item.CaptureFailure == SubstitutionSyntaxFailure.NestedHereDocumentSeparator;
            var reported = false;
            if (!item.DeclarationPrefix.IsEmpty)
            {
                using var workspace = new MemoryCapacity(Memory.Budget, 0);
                if (Tokenizer.TryReadExpansionWord(item.DeclarationPrefix, ExpansionWordSyntax.Parameter,
                        ShellQuoteKind.None, workspace, out var prefix, out _))
                    reported = await ReportWordAsync(prefix, item.PrefixEndLine).ConfigureAwait(false);
            }

            if (!reported || !fatal)
                reported = await ReportWordAsync(item.Item, item.EndLine).ConfigureAwait(false) || reported;

            if (fatal && reported)
            {
                var failure = new ExpansionFailure(ExpansionFailureKind.ReaderSyntax, ReaderSyntaxExitCode(scope));
                SetFatalExpansionError(failure);
                _state.LastExitCode = failure.ExitCode;
                return failure;
            }
        }
        return null;

        async ValueTask<bool> ReportWordAsync(Word word, int line)
        {
            using var spelling = new ByteMemoryBuilder(0, Memory.Budget);
            using var workspace = new MemoryCapacity(Memory.Budget, 0);
            if (!SyntaxRenderer.TryAppendWordDiagnostic(word, spelling, Memory.Budget, _cancellationToken))
                throw new ByteMemoryBuilder.LimitExceededException();
            var source = ShellSource.FromBytes(spelling.ToMemory());
            var token = Tokenizer.ReadUnexpectedWordToken(source, new ShellScanContext { SyntaxMemory = workspace });
            if (token == null)
                return false;
            await ReportUnexpectedSyntaxAsync(token, scope.Context.DiagnosticName, SyntaxDiagnosticOrigin.CommandSubstitution,
                GetCaptureDiagnosticLine(token, source.Bytes, lineOffset + line),
                errexit ? SyntaxDiagnosticDetail.WithoutSourceLine : SyntaxDiagnosticDetail.Complete).ConfigureAwait(false);
            return true;
        }
    }

    private ShellValue FlattenCompoundArrayItem(ShellValue selector, ShellValue value, AssignmentOperator operation)
    {
        var separator = operation == AssignmentOperator.Append ? "]+="u8 : "]="u8;
        var length = 1L + selector.Bytes.Length + separator.Length + value.Bytes.Length;
        if (length >= ByteMemoryBuilder.MaxMemoryBuilderBytes)
            throw new ByteMemoryBuilder.LimitExceededException();
        Memory.Charge(checked(32L + 4L * length));
        return ShellValue.FromBytes(ByteMemoryBuilder.CreateUnaccounted((int)length)
            .Append((byte)'[').Append(selector.Bytes.Span).Append(separator).Append(value.Bytes.Span).ToMemory());
    }

    private ShellValue QuoteCompoundOperand(ShellValue value, bool escapeLoneApostrophe)
    {
        var bytes = value.Bytes.Span;
        var length = escapeLoneApostrophe
            ? ShellArgumentEscaping.GetBashSingleQuotedLength(bytes)
            : ShellArgumentEscaping.GetLiteralSingleQuotedLength(bytes);
        if (length >= ByteMemoryBuilder.MaxMemoryBuilderBytes)
            throw new ByteMemoryBuilder.LimitExceededException();
        Memory.Charge(checked(4L * length));
        var quoted = BoundedByteMemoryBuilder.CreateUnaccounted((int)length, (int)length);
        var appended = escapeLoneApostrophe
            ? ShellArgumentEscaping.TryAppendBashSingleQuoted(quoted, bytes, length)
            : ShellArgumentEscaping.TryAppendLiteralSingleQuoted(quoted, bytes, length);
        if (!appended)
            throw new InvalidOperationException("Precomputed literal quoting length was too small.");
        return ShellValue.FromBytes(quoted.ToMemory());
    }

    private enum CompoundItemApplication { AsPrepared, GroupAssociativeWords, ConvertAssociativeToIndexed }

    /// <summary>Applies expanded items in order; selector effects observe earlier writes.</summary>
    private async Task<bool> ApplyCompoundArrayItemsAsync(
        BindingName name, AssignmentOperator operation, ArrayKind kind, IReadOnlyList<ExpandedArrayItem> expanded,
        ScopedEvaluation scope, ScopedEvaluation publicationScope, Variables targetVariables, BindingName sourceName,
        bool initializeReadonly, bool retainArrayNameref, CompoundItemApplication application)
    {
        if (kind == ArrayKind.Associative)
        {
            var target = new VariableBinding(VariableReference.ForName(name), targetVariables);
            return await ApplyAssociativeInitializerAsync(target, operation, scope, publicationScope, sourceName,
                initializeReadonly, retainArrayNameref, expanded.Count == 0 ? null : VisitPreparedItemsAsync)
                .ConfigureAwait(false);
        }

        // Word expansion sees the previous binding. Arithmetic selection and writes see
        // the replacement as it is built; a later arithmetic failure does not roll it back.
        var append = operation == AssignmentOperator.Append;
        if (!append || !targetVariables.IndexedArrays.ContainsKey(name))
        {
            IReadOnlyList<ShellValue> initial = append && targetVariables.Scalars.TryGetValue(name, out var scalar)
                ? [scalar]
                : [];
            if (append && application == CompoundItemApplication.ConvertAssociativeToIndexed
                && targetVariables.AssociativeArrays.TryGetValue(name, out var previous))
            {
                // The converted array reserves index zero, using only the shell's logical value.
                initial = [previous.TryGet(AssociativeArrayKey.Zero, out var zero) ? zero : ShellValue.Empty];
            }
            if (!targetVariables.TryAssignResolvedArray(name, initial, kind, initializeReadonly, retainArrayNameref))
                return false;
        }

        var indexed = targetVariables.IndexedArrays[name];
        indexed.MarkInitialized();

        var lastIndex = append ? indexed.MaxIndex ?? -1 : -1;
        var write = initializeReadonly ? WordExpansion.DeclarationWrite.ReadonlyInitializer : WordExpansion.DeclarationWrite.Ordinary;
        foreach (var item in expanded)
        {
            WordExpansion.ResolvedVariableReference? target;
            if (item.Subscript is { } subscript)
            {
                target = await WordExpansion.ResolveCompoundElementAsync(
                    VariableReference.ForElement(name, subscript), item.ExpandedSubscript, item.Value, item.Operator,
                    scope, targetVariables, retainArrayNameref).ConfigureAwait(false);
                if (_state.HasPendingExpansionError)
                    return false;
                if (target == null)
                    continue;
            }
            else
            {
                // Sparse storage deliberately excludes Bash's signed-overflow positions.
                if (lastIndex == long.MaxValue || !IndexedArrayIndex.TryCreate(lastIndex + 1, out var position))
                {
                    await ReportFatalExpansionAsync(name.ToValue(), ShellValue.FromText("array index overflow"), ExpansionFailureKind.Assignment, scope).ConfigureAwait(false);
                    return false;
                }
                target = new WordExpansion.ResolvedVariableReference.Indexed(name, position)
                    { InitializesArrayNameref = retainArrayNameref };
            }

            var value = item.Value;
            // Bash 5.2 prefixes reclassified += items with element zero, including earlier writes.
            if (item.PrefixWithElementZero && targetVariables.TryGetExpansionValue(name, out var previous))
                value = WordExpansion.AppendAssignmentValue(previous, value, scope);
            if (await target.AssignValueAsync(publicationScope, targetVariables, sourceName, value, item.Operator, ShellValue.Empty, write, scope)
                    .ConfigureAwait(false) is null)
                return false;
            if (target is WordExpansion.ResolvedVariableReference.Indexed element)
                lastIndex = element.Index.Value;
        }
        if (name == FieldSeparators.Name && sourceName == name)
            targetVariables.RefreshIndexedFieldSeparators();
        if (!append)
            targetVariables.ClearDirectoryStackListing(name);
        return true;

        async Task<bool> VisitPreparedItemsAsync(Func<ExpandedArrayItem, ValueTask<bool>> accept)
        {
            // Inferred associative bindings classify the first surviving word after indexed expansion.
            var groupAssociativeWords = application == CompoundItemApplication.GroupAssociativeWords;
            var pairs = groupAssociativeWords && expanded.Count != 0 && expanded[0].Subscript == null;
            for (var index = 0; index < expanded.Count; index += pairs ? 2 : 1)
            {
                CheckCancellation();
                var item = expanded[index];
                if (pairs)
                {
                    var key = Flatten(item);
                    var hasValue = index + 1 < expanded.Count;
                    var value = hasValue ? Flatten(expanded[index + 1]) : ShellValue.Empty;
                    item = new ExpandedArrayItem(ShellSource.FromBytes(key.Bytes), key, value,
                        AssignmentOperator.Replace, PrefixWithElementZero: false)
                    { Shape = hasValue ? ExpandedArrayItemShape.Pair : ExpandedArrayItemShape.KeyWithoutValue };
                }
                else if (groupAssociativeWords && item.Subscript == null)
                    item = item with { Shape = ExpandedArrayItemShape.UnsubscriptedWord };
                if (!await accept(item).ConfigureAwait(false))
                    return false;
            }
            return true;

            ShellValue Flatten(ExpandedArrayItem item) => item.Subscript == null ? item.Value
                : FlattenCompoundArrayItem(item.ExpandedSubscript, item.Value, item.Operator);
        }
    }

    /// <summary>Applies each associative element to the live append target or to a private replacement.</summary>
    private async Task<bool> ApplyAssociativeInitializerAsync(
        VariableBinding target, AssignmentOperator operation, ScopedEvaluation scope, ScopedEvaluation publicationScope, BindingName sourceName,
        bool initializeReadonly, bool retainArrayNameref, Func<Func<ExpandedArrayItem, ValueTask<bool>>, Task<bool>>? visit)
    {
        var name = target.Name;
        var owner = target.Owner;
        var write = initializeReadonly ? WordExpansion.DeclarationWrite.ReadonlyInitializer : WordExpansion.DeclarationWrite.Ordinary;
        AssociativeArray? replacement = null;
        if (operation == AssignmentOperator.Append)
        {
            if (!owner.TryDeclareResolvedArray(name, ArrayKind.Associative, ScalarArrayPromotion.RetainValue))
                return false;
            owner.AssociativeArrays[name].MarkInitialized();
        }
        else
            replacement = owner.CreateAssociativeReplacement(name, Memory);

        return (visit == null || await visit(AcceptAsync).ConfigureAwait(false))
            && (replacement == null || owner.TryAssignResolvedAssociativeArray(name, replacement, initializeReadonly, retainArrayNameref));

        async ValueTask<bool> AcceptAsync(ExpandedArrayItem item)
        {
            if (item.Shape == ExpandedArrayItemShape.UnsubscriptedWord)
            {
                using var spelling = new ByteMemoryBuilder(0, Memory.Budget);
                if (!ShellArgumentEscaping.TryAppendBashSingleQuoted(spelling, item.Value.Bytes.Span))
                    throw new ByteMemoryBuilder.LimitExceededException();
                await ReportCommandDiagnosticAsync([name.ToValue(), ShellValue.FromText(": "), ShellValue.FromBytes(spelling.ToMemory())],
                    [ShellValue.FromText("must use subscript when assigning associative array")], scope).ConfigureAwait(false);
                return true;
            }
            if (!AssociativeArrayKey.TryCreate(item.ExpandedSubscript, out var key))
            {
                await ReportPreparedEmptyKeyAsync(item).ConfigureAwait(false);
                return !_state.HasPendingExpansionError;
            }

            if (replacement == null)
            {
                var location = new WordExpansion.ResolvedVariableReference.Associative(name, key)
                    { InitializesArrayNameref = retainArrayNameref };
                return await location.AssignValueAsync(publicationScope, owner, sourceName, item.Value, item.Operator, ShellValue.Empty, write, scope)
                    .ConfigureAwait(false) != null;
            }

            // An explicit += inside a replacement reads the live binding, even after a staged write to the same key.
            ShellValue? previous = item.Operator == AssignmentOperator.Append && owner.TryReadArrayElement(name, key, out var stored)
                ? stored : null;
            var attributes = owner.GetAssignmentAttributes(name);
            if (await WordExpansion.PrepareAssignmentValueAsync(item.Value, previous, attributes, scope, ShellValue.Empty)
                    .ConfigureAwait(false) is not { } prepared)
                return false;
            replacement.Set(key, global::Lokad.Bash.Evaluation.Variables.ConvertAssignmentCase(attributes, prepared, Memory), Memory);
            return true;
        }

        async Task ReportPreparedEmptyKeyAsync(ExpandedArrayItem item)
        {
            // Declaration preparation quotes the expanded operands before the binding phase.
            using var spelling = new ByteMemoryBuilder(0, Memory.Budget);
            if (item.Shape is ExpandedArrayItemShape.Pair or ExpandedArrayItemShape.KeyWithoutValue)
                spelling.Append("''"u8);
            else
            {
                spelling.Append(item.Operator == AssignmentOperator.Append ? "['']+="u8 : "['']="u8);
                if (!ShellArgumentEscaping.TryAppendLiteralSingleQuoted(spelling, item.Value.Bytes.Span))
                    throw new ByteMemoryBuilder.LimitExceededException();
            }
            await ReportCompoundIndexFailureAsync([ShellValue.FromBytes(spelling.ToMemory())], aggregate: false, scope)
                .ConfigureAwait(false);
        }
    }

    /// <summary>Reports the rejected expanded item before later array writes can run.</summary>
    internal Task ReportCompoundIndexFailureAsync(ReadOnlySpan<ShellValue> item, bool aggregate, ScopedEvaluation scope)
    {
        if (ReaderErrexitEnabled(scope))
        {
            var status = !aggregate && _state.LastExitCode is { } previous && previous != 0 ? previous : 1;
            SetFatalExpansionError(new ExpansionFailure(ExpansionFailureKind.CompoundArrayIndex, status));
            _state.LastExitCode = status;
            PublishExpansionPipelineStatus(status, scope);
        }
        else if (aggregate)
        {
            _state.LastExitCode = 1;
            PublishExpansionPipelineStatus(1, scope);
            // Assignment-only completion uses this status only after a capture has run.
            if (_state.LastCommandSubstitutionExitCode.HasValue)
                _state.LastCommandSubstitutionExitCode = 1;
        }
        var message = aggregate ? "cannot assign to non-numeric index" : "bad array subscript";
        return ReportCommandDiagnosticAsync(item, [ShellValue.FromText(message)], scope);
    }

    private enum ExpandedArrayItemShape : byte { Element, Pair, KeyWithoutValue, UnsubscriptedWord }

    private readonly record struct ExpandedArrayItem(
        ShellSource? Subscript,
        ShellValue ExpandedSubscript,
        ShellValue Value,
        AssignmentOperator Operator,
        bool PrefixWithElementZero)
    {
        internal ExpandedArrayItemShape Shape { get; init; }
    }
}
