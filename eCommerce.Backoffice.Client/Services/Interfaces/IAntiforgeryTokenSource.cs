using System.Threading.Tasks;

namespace eCommerce.Backoffice.Client.Services.Interfaces
{
    /// <summary>
    /// Supplies the antiforgery request token for the backoffice API calls and
    /// allows discarding a token the server no longer accepts. The HTTP handler
    /// depends on this contract instead of the concrete provider so its stale
    /// token handling can be exercised with a stub.
    /// </summary>
    public interface IAntiforgeryTokenSource
    {
        Task<string> GetTokenAsync();

        void Invalidate();
    }
}
