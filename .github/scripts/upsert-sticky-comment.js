// Posts pr-comment.md as the one sticky EIP comment of the pull request: updates the oldest comment that carries this review's
// marker and deletes any other, so only one remains. Called from the "Upsert sticky PR comment" step of eip-pr-review.yml:
//   const upsert = require(process.env.GITHUB_WORKSPACE + "/.eip-repo/.github/scripts/upsert-sticky-comment.js");
//   await upsert({ github, context, core, key: process.env.EIP_COMMENT_KEY, bodyPath: "pr-comment.md" });
// The comment key (the comment-key input) names the review in the marker, so two reviews of one pull request keep a comment
// each. With no key the marker is <!-- REVIEW_HOST_REPORT -->, the marker of every earlier comment, so an existing comment is
// found and updated after an upgrade. A key of letters, digits and '-' (at most 40 characters) gives
// <!-- REVIEW_HOST_REPORT:<key> -->. A comment is this review's only when github-actions[bot] wrote it and its body starts with
// this review's marker. With no key, a bot comment of the oldest layout also counts: one that carries "EIP Review Report" and no
// "<!-- REVIEW_HOST_REPORT" marker of any review. So a comment of a person that quotes a marker, and the comment of a review with
// another key, are never edited or deleted. eip_comment_marker.py has the same rule.
"use strict";
const fs = require("fs");

const DEFAULT_MARKER = "<!-- REVIEW_HOST_REPORT -->";
const MARKER_PREFIX = "<!-- REVIEW_HOST_REPORT";
const LEGACY_SIGNATURE = "EIP Review Report";
const BOT_LOGIN = "github-actions[bot]";
const KEY_PATTERN = /^[A-Za-z0-9-]{1,40}$/;

function markerFor(key) {
  const k = key || "";
  if (k === "") return DEFAULT_MARKER;
  if (!KEY_PATTERN.test(k)) throw new Error("the comment key must be letters, digits and '-', at most 40 characters");
  return `<!-- REVIEW_HOST_REPORT:${k} -->`;
}

// True when the comment belongs to the review of this key: written by github-actions[bot], and its body starts with this
// review's marker (or, with no key, it is an oldest-layout comment with no marker of any review).
function isOwnComment(comment, key) {
  const marker = markerFor(key);
  const body = (comment && comment.body) || "";
  const user = (comment && comment.user) || {};
  if (!body || user.login !== BOT_LOGIN || user.type !== "Bot") return false;
  if (body.startsWith(marker)) return true;
  return !key && !body.includes(MARKER_PREFIX) && body.includes(LEGACY_SIGNATURE);
}

async function upsertStickyComment({ github, context, key, bodyPath }) {
  const marker = markerFor(key);
  const pr = context.payload.pull_request;
  console.log("Sticky comment upsert: head.repo.fork =", pr.head.repo.fork, "| repo =", context.repo.owner + "/" + context.repo.repo, "| PR #", pr.number, "| marker =", marker);
  if (!fs.existsSync(bodyPath)) {
    console.log("No " + bodyPath + "; skipping sticky comment.");
    return "skipped";
  }
  const body = fs.readFileSync(bodyPath, "utf8");
  if (!body.startsWith(marker)) {
    console.log("Comment body missing marker; skipping.");
    return "skipped";
  }
  if (!body.includes("What is EIP?")) {
    console.log("Comment body missing 'What is EIP?'; skipping to avoid posting minimal report.");
    return "skipped";
  }
  const { owner, repo } = context.repo;
  const issue_number = pr.number;
  const comments = await github.paginate(github.rest.issues.listComments, { owner, repo, issue_number, per_page: 100 });
  const own = comments.filter((c) => isOwnComment(c, key)).sort((a, b) => a.id - b.id);
  const toUpdate = own[0];
  try {
    let action;
    if (toUpdate) {
      await github.rest.issues.updateComment({ owner, repo, comment_id: toUpdate.id, body });
      console.log("Updated existing EIP comment (id " + toUpdate.id + "). New Run link in comment points to this run.");
      action = "updated";
    } else {
      await github.rest.issues.createComment({ owner, repo, issue_number, body });
      console.log("Created new EIP comment.");
      action = "created";
    }
    for (const c of own.slice(1)) {
      await github.rest.issues.deleteComment({ owner, repo, comment_id: c.id });
      console.log("Deleted duplicate EIP comment (id " + c.id + ").");
    }
    return action;
  } catch (err) {
    console.error("Upsert failed:", err.message);
    if (err.response) console.error("Status:", err.response.status, "data:", JSON.stringify(err.response.data));
    throw err;
  }
}

module.exports = upsertStickyComment;
module.exports.markerFor = markerFor;
module.exports.isOwnComment = isOwnComment;
module.exports.DEFAULT_MARKER = DEFAULT_MARKER;
