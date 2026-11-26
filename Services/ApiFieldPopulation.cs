using System.Diagnostics;
using System.Text;

namespace AutoWeaver.Services;

/// <summary>Runtime-only response. Never serialize this object into a workflow, report, or diagnostic.</summary>
public sealed class ApiValueResponse(string originalResponse, string value)
{
    public string OriginalResponse { get; } = originalResponse;
    public string Value { get; } = value;
    public List<string> DecodingTransformations { get; } = new();
    public override string ToString() => "API response [redacted]";
}

public sealed class ApiFieldSnapshot
{
    public bool Available { get; set; }
    public string Tag { get; set; } = "";
    public string Type { get; set; } = "";
    public string DocumentId { get; set; } = "";
    public bool Editable { get; set; }
    public bool Focused { get; set; }
    public string Actual { get; set; } = "";
    public int MaxLength { get; set; } = -1;
    public int SelectionStart { get; set; } = -1;
    public int SelectionEnd { get; set; } = -1;
    public bool Password => Type.Equals("password", StringComparison.OrdinalIgnoreCase);
    public override string ToString() => "API field [redacted]";
}

/// <summary>One fetched response and its audited expected value, shared by every input attempt.</summary>
public sealed class ApiInputValue
{
    public ApiValueResponse Response { get; }
    public string Normalized { get; }
    public string Expected { get; private set; }
    public bool Password { get; }
    public bool ContentEditable { get; }
    public string DocumentId { get; }
    public string LeadingWhitespace { get; }
    public string TrailingWhitespace { get; }
    public bool HasAttempted { get; private set; }
    private bool _insertionPrepared;
    public List<string> Transformations { get; } = new();

    public ApiInputValue(ApiValueResponse response, ApiFieldSnapshot target)
    {
        Response = response;
        Transformations.AddRange(response.DecodingTransformations);
        Password = target.Password;
        ContentEditable = target.Editable;
        DocumentId = target.DocumentId;
        var value = response.Value;
        var start = 0; var end = value.Length;
        if (!Password)
        {
            while (start < end && char.IsWhiteSpace(value[start])) start++;
            while (end > start && char.IsWhiteSpace(value[end - 1])) end--;
        }
        LeadingWhitespace = value[..start];
        TrailingWhitespace = value[end..];
        value = value[start..end];
        if (start != 0 || end != response.Value.Length)
            Transformations.Add($"removed leading [{DescribeWhitespace(LeadingWhitespace)}]; trailing [{DescribeWhitespace(TrailingWhitespace)}]");
        // HTML textarea values use LF. This preserves each line break and all other interior characters.
        if (!Password && (target.Tag == "textarea" || target.Editable) && value.Contains('\r'))
        {
            var crlf = value.Split("\r\n").Length - 1;
            Transformations.Add($"multiline browser line endings: {crlf} CRLF and {value.Count(c => c == '\r') - crlf} CR converted to LF");
            value = value.Replace("\r\n", "\n").Replace('\r', '\n');
        }
        Normalized = Expected = value;
    }

    public void PrepareInsertion(ApiFieldSnapshot target)
    {
        if (_insertionPrepared) return;
        if (!target.Available || target.SelectionStart < 0 || target.SelectionEnd < target.SelectionStart || target.SelectionEnd > target.Actual.Length)
            throw new InvalidOperationException("API typing cannot safely determine the insertion position. Use a fill step for this field.");
        Expected = target.Actual[..target.SelectionStart] + Normalized + target.Actual[target.SelectionEnd..];
        _insertionPrepared = true;
    }

    public void MarkAttempted() => HasAttempted = true;

    public bool IsPermittedRepresentation(string actual)
    {
        if (Password || Expected.Length == 0) return false;
        var left = actual.Trim(); var right = Expected.Trim();
        if (left.Length != right.Length) return false;
        for (var i = 0; i < left.Length; i++)
            if (left[i] != right[i] && !(ContentEditable && right[i] == ' ' && left[i] == '\u00a0')) return false;
        return true;
    }

    public void AcceptRepresentation(string actual, Action<string>? log)
    {
        if (actual == Expected) return;
        if (!IsPermittedRepresentation(actual)) throw new InvalidOperationException("The field changed meaningful API content.");
        if (ContentEditable)
        {
            var observed = actual.Trim(); var expected = Expected.Trim();
            var positions = Enumerable.Range(0, expected.Length).Where(i => expected[i] == ' ' && observed[i] == '\u00a0').ToArray();
            if (positions.Length > 0)
            {
                var representation = "contenteditable represented U+0020 as U+00A0 at zero-based trimmed UTF-16 offsets " + string.Join(",", positions);
                Transformations.Add(representation); log?.Invoke("API normalization: " + representation + "; content redacted.");
            }
        }
        var change = $"page edge whitespace: expected leading [{DescribeWhitespace(Expected[..(Expected.Length - Expected.TrimStart().Length)])}], trailing [{DescribeWhitespace(Expected[Expected.TrimEnd().Length..])}]; observed leading [{DescribeWhitespace(actual[..(actual.Length - actual.TrimStart().Length)])}], trailing [{DescribeWhitespace(actual[actual.TrimEnd().Length..])}]";
        Transformations.Add(change);
        Expected = actual;
        log?.Invoke("API normalization: " + change + "; content redacted.");
    }

    public void Log(Action<string>? log)
    {
        log?.Invoke(Password ? "API input: password policy; original value retained unchanged; content redacted."
            : $"API input: original response retained in memory; normalized length {Normalized.Length}; content redacted.");
        foreach (var change in Transformations) log?.Invoke("API normalization: " + change + "; content redacted.");
    }

    // Run-length encoding is lossless and keeps large runs of spaces compact. Only whitespace is accepted.
    public static string DescribeWhitespace(string text)
    {
        var result = new StringBuilder();
        for (var i = 0; i < text.Length;)
        {
            if (!char.IsWhiteSpace(text[i])) throw new ArgumentException("Whitespace diagnostics cannot contain content.");
            var j = i + 1; while (j < text.Length && text[j] == text[i]) j++;
            if (result.Length > 0) result.Append(' ');
            result.Append($"U+{(int)text[i]:X4}×{j - i}"); i = j;
        }
        return result.Length == 0 ? "none" : result.ToString();
    }
    public override string ToString() => "API input [redacted]";
}

public enum ApiInputMethod { Typing, InsertText, NativeSetter }
public sealed class ApiFieldTransientException : Exception;

/// <summary>Engine-independent stable read-back, lossless normalization, and bounded method escalation.</summary>
public static class ApiFieldPopulation
{
    public static async Task PopulateAsync(ApiInputValue input, ApiFieldSnapshot initial, bool insert, int timeout,
        Func<CancellationToken, Task<ApiFieldSnapshot>> read,
        Func<ApiInputMethod, string, bool, CancellationToken, Task> write,
        Func<bool> sameDocument, Func<bool> canRepeat, Action<string>? log, CancellationToken ct,
        Func<CancellationToken, Task>? beforePoll = null)
    {
        if (input.Normalized.Length == 0)
            throw new InvalidOperationException("API returned an empty value after normalization. The field was not changed.");
        if (input.DocumentId.Length > 0 && initial.DocumentId != input.DocumentId)
            throw new InvalidOperationException("The target frame navigated while the API value was fetched. The field was not changed.");
        if (initial.Password != input.Password || initial.Editable != input.ContentEditable)
            throw new InvalidOperationException("The field's password policy changed before API entry. The field was not changed.");
        if (initial.MaxLength >= 0 && input.Normalized.Length > initial.MaxLength)
            throw new InvalidOperationException("API value exceeds the field's maximum length. The field was not changed.");
        if (initial.Tag == "input" && input.Normalized.IndexOfAny(['\r', '\n']) >= 0)
            throw new InvalidOperationException("API value contains internal line breaks that a single-line field cannot preserve. Use a multiline field or correct the API response.");
        if (insert) input.PrepareInsertion(initial);
        if (initial.MaxLength >= 0 && input.Expected.Length > initial.MaxLength)
            throw new InvalidOperationException("API insertion would exceed the field's maximum length. The field was not changed.");
        ApiFieldSnapshot? last = null;
        foreach (var method in Enum.GetValues<ApiInputMethod>())
        {
            ct.ThrowIfCancellationRequested();
            if (!sameDocument()) throw new InvalidOperationException("The page navigated before API input verification; input was not repeated.");
            if (method != ApiInputMethod.Typing && !canRepeat())
                throw new InvalidOperationException("API input could not be verified after a possible server-side action. It was not repeated.");
            if (method == ApiInputMethod.NativeSetter && initial.Editable) break; // Do not destroy rich-editor markup.
            log?.Invoke($"API input attempt {(int)method + 1}/3: {method}; reusing the retained response and expected value.");
            try
            {
                var current = await read(ct).WaitAsync(TimeSpan.FromMilliseconds(timeout), ct);
                if (current.Available && initial.DocumentId.Length > 0 && current.DocumentId != initial.DocumentId)
                    throw new InvalidOperationException("The target frame navigated before API input recovery; input was not repeated.");
                if (current.Available && (current.Password != input.Password || current.Tag != initial.Tag || current.Editable != initial.Editable))
                    throw new InvalidOperationException("The field's type or password policy changed before API input recovery.");
                var insertion = insert && method == ApiInputMethod.Typing && !input.HasAttempted;
                input.MarkAttempted();
                using var entryDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                entryDeadline.CancelAfter(timeout);
                try { await write(method, insertion ? input.Normalized : input.Expected, insertion, entryDeadline.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { log?.Invoke("API entry reached its time limit; checking the retained value before recovery."); }
            }
            catch (ApiFieldTransientException) { log?.Invoke("API input target changed during entry; checking the current field before recovery."); }
            catch (TimeoutException) { log?.Invoke("API input target did not become ready in time; checking the current field before recovery."); }
            var watch = Stopwatch.StartNew();
            string? candidate = null; long stableSince = 0;
            var settle = Math.Min(500, Math.Max(50, timeout / 2));
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var finalRead = watch.ElapsedMilliseconds >= timeout;
                if (!sameDocument()) throw new InvalidOperationException("The page navigated before API input verification; input was not repeated.");
                if (beforePoll != null) { watch.Stop(); await beforePoll(ct); watch.Start(); }
                try { last = await read(ct).WaitAsync(TimeSpan.FromMilliseconds(Math.Max(1, timeout - watch.ElapsedMilliseconds)), ct); }
                catch (ApiFieldTransientException) { last = null; }
                catch (TimeoutException) { break; }
                if (!sameDocument()) throw new InvalidOperationException("The page navigated during API input verification; input was not repeated.");
                if (last?.Available == true && initial.DocumentId.Length > 0 && last.DocumentId != initial.DocumentId)
                    throw new InvalidOperationException("The target frame navigated during API input verification; input was not repeated.");
                if (last?.Available == true && (last.Password != input.Password || last.Editable != initial.Editable || last.Tag != initial.Tag))
                    throw new InvalidOperationException("The field's type or password policy changed during API input; verification stopped.");
                var acceptable = last?.Available == true && (last.Actual == input.Expected || input.IsPermittedRepresentation(last.Actual));
                if (!acceptable) candidate = null;
                else
                {
                    if (candidate != last!.Actual) { candidate = last.Actual; stableSince = watch.ElapsedMilliseconds; }
                    if (watch.ElapsedMilliseconds - stableSince >= settle && watch.ElapsedMilliseconds >= Math.Min(750, timeout * 3 / 4))
                    {
                        input.AcceptRepresentation(last.Actual, log);
                        if (last.Actual != input.Expected) throw new InvalidOperationException("API input verification lost its expected value.");
                        log?.Invoke("API input verified: exact match against the audited expected value, stable after page processing.");
                        return;
                    }
                }
                if (finalRead) break;
                await Task.Delay(Math.Min(25, Math.Max(1, timeout - (int)watch.ElapsedMilliseconds)), ct);
            }
            log?.Invoke("API input did not settle to its expected value; escalating to the next supported input method.");
        }
        throw new InvalidOperationException("API fill verification failed after bounded input recovery. "
            + FillMismatch.Describe(last?.Available == true ? last.Actual : null, input.Expected, last?.MaxLength ?? -1)
            + " The workflow stopped before the next action.");
    }
}

/// <summary>The same field read and native setter in WebView2 and Patchright. Values never enter diagnostics.</summary>
public static class ApiFieldDom
{
    public const string Script = """
    (e, command) => {
      if (!e.matches('input,textarea,select') && !e.isContentEditable) { const label=e.closest('label'); if(label?.control) e=label.control; }
      if (command?.action === 'focus') e.focus();
      if (command?.action === 'set') {
        if (!e.matches('input,textarea') || e.disabled || e.readOnly) throw new Error('API native setter is unavailable for this field');
        e.focus();
        const proto=e.tagName==='INPUT' ? HTMLInputElement.prototype : HTMLTextAreaElement.prototype;
        Object.getOwnPropertyDescriptor(proto,'value').set.call(e,command.value);
        e.dispatchEvent(new InputEvent('input',{bubbles:true,composed:true,inputType:'insertText',data:command.value}));
        if (e.isConnected) e.dispatchEvent(new Event('change',{bubbles:true}));
      }
      const editable=e.isContentEditable && !('value' in e);
      function editableText(root) {
        let text='';
        function visit(node) {
          if (node.nodeType===Node.TEXT_NODE) { text+=node.data; return; }
          if (node.nodeType!==Node.ELEMENT_NODE) return;
          if (node.tagName==='BR') { text+='\n'; return; }
          const block=node!==root && /^(block|flex|grid|list-item|table-row)$/.test(getComputedStyle(node).display);
          if (block && text && !text.endsWith('\n')) text+='\n';
          for (const child of node.childNodes) visit(child);
          if (block && node.nextSibling && !text.endsWith('\n')) text+='\n';
        }
        visit(root); return text;
      }
      const actual=editable?editableText(e):String(e.value??'');
      const doc=e.ownerDocument;
      if (!doc.__autoweaverApiDocumentId) Object.defineProperty(doc,'__autoweaverApiDocumentId',{value:Array.from(crypto.getRandomValues(new Uint32Array(4))).join('-')});
      let start=typeof e.selectionStart==='number'?e.selectionStart:-1, end=typeof e.selectionEnd==='number'?e.selectionEnd:-1;
      // Only map rich-editor selections when DOM text offsets match the value used by verification.
      if (editable && e.textContent === actual) {
        const selection=e.ownerDocument.getSelection();
        if (selection?.rangeCount && e.contains(selection.anchorNode) && e.contains(selection.focusNode)) {
          const range=selection.getRangeAt(0), prefix=range.cloneRange(); prefix.selectNodeContents(e); prefix.setEnd(range.startContainer,range.startOffset);
          start=prefix.toString().length; end=start+range.toString().length;
        }
      }
      return {Available:true,Tag:e.tagName.toLowerCase(),Type:e.type||'',Editable:editable,
        DocumentId:doc.__autoweaverApiDocumentId,
        Focused:(e.getRootNode().activeElement||e.ownerDocument.activeElement)===e,
        Actual:actual,MaxLength:typeof e.maxLength==='number'?e.maxLength:-1,
        SelectionStart:start,SelectionEnd:end};
    }
    """;
}
