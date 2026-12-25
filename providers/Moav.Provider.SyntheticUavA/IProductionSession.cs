using System.Threading.Channels;
using Moav.Provider.Abstractions;

namespace Moav.Provider.SyntheticUavA;

/// <summary>One lifecycle start of production, as the provider and its single reader see it.</summary>
internal interface IProductionSession
{
    /// <summary>Source session ID of the reports produced now.</summary>
    string Id { get; }

    ChannelReader<IncomingReport> Reports { get; }

    /// <summary>True after release: the reader must stop without draining buffered reports.</summary>
    bool Abandoned { get; }

    /// <summary>Starts the production loop; it runs synchronously up to its first wait.</summary>
    Task Start();

    /// <summary>Stops production. Reports already buffered stay readable.</summary>
    void Stop();

    /// <summary>Stops production and tells the reader to finish immediately.</summary>
    void Abandon();
}
