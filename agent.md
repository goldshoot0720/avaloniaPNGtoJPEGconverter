# 專案協作約定

本專案的遠端儲存庫為 [goldshoot0720/avaloniaPNGtoJPEGconverter](https://github.com/goldshoot0720/avaloniaPNGtoJPEGconverter)，預設分支為 `main`。

完成使用者要求的變更後，自動執行以下流程：

1. 執行 `dotnet build`。涉及介面或轉檔流程時，一併驗證本次修改的操作。
2. 檢查差異，只暫存本次任務的檔案，以描述實際變更的訊息建立 Git 提交。
3. 使用者未指定其他分支時，將提交推送到 `origin/main`。若遠端已有新提交，先取得並整合遠端變更，再重新驗證。
4. 確認遠端已收到提交，回報分支與提交連結。若驗證或推送失敗，回報原因與目前狀態。
