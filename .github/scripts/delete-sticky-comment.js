// Deletes every comment of this review on the pull request: the comments that upsert-sticky-comment.js would update or delete
// (github-actions[bot], body starting with this review's marker). Called from the "Delete this review's earlier PR comment" step of
// eip-pr-review.yml when post-comment is false:
//   const remove = require(process.env.GITHUB_WORKSPACE + "/.eip-repo/.github/scripts/delete-sticky-comment.js");
//   await remove({ github, context, key: process.env.EIP_COMMENT_KEY });
// With no key the marker is the default one, so the step would delete the default review's comment; the workflow runs it only
// when the caller asked for no comment, and only this review's own comments match. Returns the number of comments deleted.
"use strict";
const { isOwnComment } = require("./upsert-sticky-comment.js");

async function deleteStickyComments({ github, context, key }) {
  const pr = context.payload.pull_request;
  if (!pr) return 0;
  const { owner, repo } = context.repo;
  const comments = await github.paginate(github.rest.issues.listComments, { owner, repo, issue_number: pr.number, per_page: 100 });
  let deleted = 0;
  for (const c of comments.filter((comment) => isOwnComment(comment, key))) {
    await github.rest.issues.deleteComment({ owner, repo, comment_id: c.id });
    console.log("Deleted earlier EIP comment (id " + c.id + "): this review posts no comment.");
    deleted++;
  }
  return deleted;
}

module.exports = deleteStickyComments;
