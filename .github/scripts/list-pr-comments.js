// Lists the comments of the pull request and writes the part the Setup status decision reads (the author type, the author login
// and the body of each comment) to <dir>/comments.json. Called from an actions/github-script step of eip-pr-review.yml:
//   const list = require(process.env.GITHUB_WORKSPACE + "/.eip-repo/.github/scripts/list-pr-comments.js");
//   await list({ github, context, core, dir: process.env.RUNNER_TEMP + "/eip-setup-status" });
// The step output `path` is the file written. Nothing else of a comment (id, URL) leaves this script.
"use strict";
const fs = require("fs");
const path = require("path");

function slim(comments) {
  return comments.map((c) => ({ userType: c.user ? c.user.type : "", login: c.user ? c.user.login : "", body: c.body || "" }));
}

async function listPrComments({ github, context, core, dir }) {
  const comments = await github.paginate(github.rest.issues.listComments, {
    owner: context.repo.owner,
    repo: context.repo.repo,
    issue_number: context.payload.pull_request.number,
    per_page: 100,
  });
  const out = path.join(dir, "comments.json");
  fs.mkdirSync(dir, { recursive: true });
  fs.writeFileSync(out, JSON.stringify(slim(comments)));
  core.setOutput("path", out);
}

module.exports = listPrComments;
module.exports.slim = slim;
