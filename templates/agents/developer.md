## custos（検証の仕組み）

このリポジトリは custos で検証しています。作業を始める前に、custos の AI 向けの指示書を読み、それに従ってください。

- 指示書：`{{developer_guide}}`
- 要点：コミットは `git commit` ではなく `custos commit --type <feat|fix|refactor|test|chore> -m "<説明>"` で行う。実装中に見つけて直したバグは、`fix` でコミットする（それがバグの登録になる）。
