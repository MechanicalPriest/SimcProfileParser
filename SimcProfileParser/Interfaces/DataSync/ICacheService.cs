using SimcProfileParser.Model.DataSync;
using System.Threading.Tasks;

namespace SimcProfileParser.Interfaces.DataSync
{
    /// <summary>
    /// A service for keeping local parsed json files ready for use.
    /// </summary>
    internal interface ICacheService
    {
        /// <summary>
        /// The directory the cache service stores its files for the current branch and PTR setting
        /// </summary>
        string BaseFileDirectory { get; }

        /// <summary>
        /// Get back the parsed file contents from disk
        /// </summary>
        /// <typeparam name="T">Return type to attempt to deserialise into</typeparam>
        /// <param name="fileType">Type of parsed file to return</param>
        /// <returns></returns>
        Task<T> GetParsedFileContentsAsync<T>(SimcParsedFileType fileType);

        /// <summary>
        /// Set to TRUE to use PTR data for data extraction
        /// </summary>
        bool UsePtrData { get; }
        /// <summary>
        /// Set the flag to use PTR data for data extraction
        /// </summary>
        /// <param name="usePtrData">TRUE for using PTR data</param>
        void SetUsePtrData(bool usePtrData);
        /// <summary>
        /// The github branch name to use for data extraction
        /// </summary>
        string UseBranchName { get; }
        /// <summary>
        /// Set the github branch name to use for data extraction
        /// </summary>
        /// <param name="branchName">e.g. thewarwithin</param>
        void SetUseBranchName(string branchName);

        /// <summary>
        /// Clears the cached data for the current branch and PTR setting from memory and disk.
        /// </summary>
        Task ClearCacheAsync();
    }
}
