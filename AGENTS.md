# Agent instructions

- Tests are for people to write. Do not draft or create tests.
- Run existing tests when relevant and report their results.
- If tests fail or appear broken, investigate and work with the user to rewrite
  them or otherwise respond; do not silently change tests to make them pass.

- Use the PLAN.md in the workspace root to plan features and changes. Record progress using that file as well.
- Make a different task list for each feature or domain. If the results of a plan crosses domains (we introduce a security or CI task on a feature request, for example)
  or the user makes a side note or request, make a new item under that other domain heading.
- If you are unsure of the domain of a request or task, ask the user.
- Use a Markdown signal (strikethrough or a leading emoji) to indicate tasks that were completed.
- If you start a new task and there are completed tasks under that domain or feature heading, delete them. Do not remove domain headings.