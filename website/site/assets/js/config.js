// Site settings. The HTML pages also link to the repository directly (so links work without JavaScript);
// if the repository is renamed, change it here and search-replace it in index.html and docs.html.
export const SITE = Object.freeze({
  // GitHub "owner/name" used for the live release data.
  repo: "DEORA2/Whales-ARDUINO-CUDA--AIMMY-FORK",
  // Invite link for a Whales Discord. Empty = no Discord buttons are shown.
  discordUrl: "",
  // How long GitHub API answers are reused from localStorage before asking again (unauthenticated limit: 60 requests/hour per visitor IP).
  cacheMinutes: 30,
  // Release assets are matched by these patterns.
  fullAssetPattern: /-Debug-x64\.zip$/i,
  appOnlyAssetPattern: /-app-only-.*\.zip$/i,
  // How many releases the changelog shows.
  changelogCount: 6,
});
