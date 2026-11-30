using System.ClientModel.Primitives;

namespace CrestApps.Core.Tests.Support;

internal sealed class TestPipelineResponse : PipelineResponse
{
    private readonly TestPipelineResponseHeaders _headers;

    public TestPipelineResponse(int status, params (string Name, string Value)[] headers)
    {
        Status = status;
        _headers = new TestPipelineResponseHeaders(headers);
    }

    public override int Status { get; }

    public override string ReasonPhrase => string.Empty;

    public override Stream ContentStream { get; set; }

    public override BinaryData Content => BinaryData.Empty;

    protected override PipelineResponseHeaders HeadersCore => _headers;

    public override BinaryData BufferContent(CancellationToken cancellationToken = default)
    {
        return BinaryData.Empty;
    }

    public override ValueTask<BinaryData> BufferContentAsync(CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult(BinaryData.Empty);
    }

    public override void Dispose()
    {
    }

    private sealed class TestPipelineResponseHeaders : PipelineResponseHeaders
    {
        private readonly Dictionary<string, string> _values;

        public TestPipelineResponseHeaders((string Name, string Value)[] headers)
        {
            _values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var (name, value) in headers)
            {
                _values[name] = value;
            }
        }

        public override IEnumerator<KeyValuePair<string, string>> GetEnumerator()
        {
            return _values.GetEnumerator();
        }

        public override bool TryGetValue(string name, out string value)
        {
            return _values.TryGetValue(name, out value);
        }

        public override bool TryGetValues(string name, out IEnumerable<string> values)
        {
            if (_values.TryGetValue(name, out var value))
            {
                values = [value];

                return true;
            }

            values = null;

            return false;
        }
    }
}
