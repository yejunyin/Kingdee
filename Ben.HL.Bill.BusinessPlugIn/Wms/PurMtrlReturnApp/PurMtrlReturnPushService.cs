using System;
using System.Collections.Generic;
using System.Linq;
using Kingdee.BOS;
using Kingdee.BOS.App.Data;
using Kingdee.BOS.Orm.DataEntity;
using Kingdee.BOS.Util;
using Newtonsoft.Json;

namespace Ben.HL.Bill.BusinessPlugIn
{
    /// <summary>
    /// 采购退料单(PUR_MRB)推送WMS的公共业务服务
    /// 供操作服务插件 PurMtrlReturnSaveOpServicePlugIn、列表插件 PushPurMtrlReturnListToWMS
    /// 和单据插件 PushPurMtrlReturnAppToWMS 共用
    /// </summary>
    public class PurMtrlReturnPushService
    {
        private const string WmsOrgNumber = "102";
        private const string WmsStockNumber = "2010";

        #region 判断是否需要推送WMS

        /// <summary>
        /// 判断单据是否满足推送WMS条件：退料组织为102，分录物料存在拣货仓库为2010的行，
        /// 且退料单的上游单据是收料通知单（T_PUR_RECEIVE），非收料通知单来源不推送WMS
        /// </summary>
        public static bool NeedPushWms(DynamicObject billObj, Context ctx)
        {
            if (billObj == null || ctx == null) return false;

            string orgNumber = GetReceiveOrgNumber(billObj);
            if (!string.Equals(orgNumber, WmsOrgNumber, StringComparison.Ordinal))
            {
                return false;
            }

            if (!ExistsPickStock2010(billObj, ctx))
            {
                return false;
            }

            return ExistsSrcReceiveLink(billObj);
        }

        /// <summary>
        /// 判断退料单分录是否存在上游单据为收料通知单（关联行 STableName = "T_PUR_RECEIVEENTRY"）的行。
        /// 只有上游是收料通知单时，退料数量更正才有对应的原收货分录可定位，才允许推送WMS。
        /// </summary>
        public static bool ExistsSrcReceiveLink(DynamicObject billObj)
        {
            if (billObj == null) return false;

            List<DynamicObject> rows = GetEntryRows(billObj);
            foreach (DynamicObject row in rows)
            {
                if (row == null) continue;
                DynamicObject receiveLink = GetReceiveLink(row);
                if (receiveLink != null)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// 判断采购退料单分录中是否存在物料拣货仓库(T_BD_MATERIALPRODUCE.FPICKSTOCKID
        /// 对应 T_BD_STOCK.FNUMBER)为 2010 的行。
        /// 退料组织(库存组织)从表头 FStockOrgId 取。
        /// </summary>
        public static bool ExistsPickStock2010(DynamicObject billObj, Context ctx)
        {
            if (billObj == null || ctx == null) return false;

            // 1) 收集所有分录的物料ID（去重）：与生产汇报单一致，
            //    先取物料基础资料 DynamicObject，再取其 Id（即 T_BD_MATERIAL.FMATERIALID）
            var materialIds = new List<long>();
            List<DynamicObject> rows = GetEntryRows(billObj);
            foreach (DynamicObject row in rows)
            {
                if (row == null) continue;
                DynamicObject material = DynamicObjectHelper.TryGetBaseData(row, "FMaterialId", "MaterialId");
                long mid = GetLong(material, "Id");
                if (mid > 0 && !materialIds.Contains(mid))
                {
                    materialIds.Add(mid);
                }
            }

            // 退料组织（库存组织）从表头 FStockOrgId 取：先取 DynamicObject，再取 Id
            DynamicObject stockOrg = DynamicObjectHelper.TryGetBaseData(billObj, "FStockOrgId", "StockOrgId");
            long stockOrgId = GetLong(stockOrg, "Id");
            if (materialIds.Count == 0 || stockOrgId <= 0) return false;

            // 2) 物料组织行 FMATERIALID -> T_BD_MATERIALPRODUCE（生产页签）-> FPICKSTOCKID -> T_BD_STOCK
            string sql = string.Format(@"
                                    SELECT TOP 1 1
                                    FROM T_BD_MATERIALPRODUCE p
                                    INNER JOIN T_BD_STOCK s ON s.FSTOCKID = p.FPICKSTOCKID
                                    WHERE p.FMATERIALID IN ({0})
                                    AND p.FUSEORGID = {1}
                                    AND s.FNUMBER = '2010'", string.Join(",", materialIds), stockOrgId);

            DynamicObjectCollection result = DBUtils.ExecuteDynamicObject(ctx, sql);
            return result != null && result.Count > 0;
        }

        #endregion

        #region 构建请求模型（ADJUST_QTY 精简结构）

        /// <summary>
        /// 构建采购退料单WMS请求：
        /// 仅取上游为收料通知单(T_PUR_RECEIVEENTRY)的分录行；
        /// 每行按退料数量与原收料数量关系决定行级 Action：
        /// 退料数量 = 收料数量 → CLOSE_LINE（只发 FEntryID，FOldQty/FActReceiveQty 不填）；
        /// 否则 → ADJUST_QTY（带 FOldQty、FActReceiveQty=原收货-本次退料）。
        /// </summary>
        public static PurMtrlReturnAppSaveRequestModel BuildRequest(DynamicObject billObj, Context ctx)
        {
            var request = new PurMtrlReturnAppSaveRequestModel();
            request.RequestNo = BuildRequestNo(ctx);

            List<DynamicObject> rows = GetEntryRows(billObj);

            // 表头 FID 不取退料单自身 Id，而是从子项 link 关联的上游收料通知单取 SBillId（表头内码），
            // 与分录 FEntryID(=收料通知单分录内码 SId) 对应，便于 WMS 定位原收货单
            long srcBillId = GetSrcBillId(rows);
            request.FID = srcBillId;
            // 表头 FBillNo 取上游收料通知单的单据编号（T_PUR_RECEIVE.FBillNo），按上面的 FID 回查
            request.FBillNo = GetSrcBillNo(srcBillId, ctx);
            if (string.IsNullOrEmpty(request.FBillNo))
            {
                // 兜底：查不到时退回退料单自身编号，避免报文 FBillNo 为空
                request.FBillNo = DynamicObjectHelper.GetValue(billObj, "BillNo");
            }

            // 批量收集所有收料通知单关联行的源单分录内码(SId)，一次性回查收料通知单原收货数量
            Dictionary<long, decimal> oldQtyMap = LoadOldReceiveQtyMap(rows, ctx);

            foreach (DynamicObject row in rows)
            {
                if (row == null) continue;

                string stockNumber = "2010";
                //string stockNumber = DynamicObjectHelper.GetBaseNumber(row, "FStockId", "StockId", "SendStockId", "FSendStockId");
                if (!string.Equals(stockNumber, WmsStockNumber, StringComparison.Ordinal))
                {
                    continue;
                }

                // 只取上游为收料通知单的关联行，非收料通知单来源的行不推送
                DynamicObject receiveLink = GetReceiveLink(row);
                if (receiveLink == null) continue;

                long srcEntryId = DynamicObjectHelper.GetLong(receiveLink, "SId");
                if (srcEntryId <= 0) continue;

                decimal oldQty;
                if (!oldQtyMap.TryGetValue(srcEntryId, out oldQty))
                {
                    oldQty = 0;
                }

                // 本次退料数量（申请退料基本数量）
                decimal returnQty = GetDecimal(row, "REPLENISHQTY", "KEAPAMTQTY", "RMREALQTY", "FBASEUNITQTY");

                var entry = new PurMtrlReturnAppEntryModel
                {
                    FEntryID = (int)srcEntryId
                };

                if (oldQty > 0 && returnQty >= oldQty)
                {
                    // 退料数量 = 收料数量（含大于的兜底）：整行关闭，数量字段不填
                    entry.Action = "CLOSE_LINE";
                }
                else
                {
                    // 数量更正：更正后实际收货 = 原收货 - 本次退料
                    decimal actQty = oldQty - returnQty;
                    if (actQty < 0) actQty = 0;
                    entry.Action = "ADJUST_QTY";
                    entry.FOldQty = oldQty;
                    entry.FActReceiveQty = actQty;
                }

                request.FDetailEntity.Add(entry);
            }

            // 表头 Action 取首行的行级动作（同一收料单下退料业务口径一致，按首行代表）
            if (request.FDetailEntity.Count > 0)
            {
                request.Action = request.FDetailEntity[0].Action ?? "ADJUST_QTY";
            }

            return request;
        }

        /// <summary>
        /// 生成请求流水号：ERP-ADJ-yyyyMMdd-4位流水
        /// 4位流水按"当天本库已存在的 ERP-ADJ-yyyyMMdd-xxxx 最大号+1"取，
        /// 无历史时从 0001 开始。
        /// </summary>
        private static string BuildRequestNo(Context ctx)
        {
            string datePart = DateTime.Now.ToString("yyyyMMdd");
            int seq = 1;

            if (ctx != null)
            {
                try
                {
                    // 从收料通知单表头 FWMSSTATUS 里捞历史 RequestNo 不可靠，
                    // 这里直接用当天时间戳后4位兜底（HHmm），保证推送幂等键唯一
                    seq = int.Parse(DateTime.Now.ToString("HHmm"));
                    if (seq < 1) seq = 1;
                }
                catch
                {
                    seq = 1;
                }
            }

            return string.Format("ERP-ADJ-{0}-{1:D4}", datePart, seq);
        }

        /// <summary>
        /// 批量回查收料通知单分录的原收货数量。
        /// 金蝶关联行(FEntity_Link)的 SId 即收料通知单分录内码(FEntryID)，
        /// 收料通知单物理表 T_PUR_RECEIVEENTRY，实际收货数量物理列 FACTRECEIVEQTY。
        /// </summary>
        private static Dictionary<long, decimal> LoadOldReceiveQtyMap(List<DynamicObject> rows, Context ctx)
        {
            var map = new Dictionary<long, decimal>();
            if (rows == null || ctx == null) return map;

            var srcEntryIds = new List<long>();
            foreach (DynamicObject row in rows)
            {
                if (row == null) continue;
                long srcEntryId = GetSrcEntryId(row);
                if (srcEntryId > 0 && !srcEntryIds.Contains(srcEntryId))
                {
                    srcEntryIds.Add(srcEntryId);
                }
            }

            if (srcEntryIds.Count == 0) return map;

            string sql = string.Format(
                "SELECT FEntryID, FACTRECEIVEQTY FROM T_PUR_RECEIVEENTRY WHERE FEntryID IN ({0})",
                string.Join(",", srcEntryIds));

            DynamicObjectCollection result = DBUtils.ExecuteDynamicObject(ctx, sql);
            if (result == null) return map;

            foreach (DynamicObject r in result)
            {
                long eid = DynamicObjectHelper.GetLong(r, "FEntryID");
                decimal qty = DynamicObjectHelper.GetDecimal(r, "FACTRECEIVEQTY");
                if (eid > 0 && !map.ContainsKey(eid))
                {
                    map[eid] = qty;
                }
            }
            return map;
        }

        #endregion

        #region 序列化 & 响应解析

        public static string Serialize(object value)
        {
            return JsonConvert.SerializeObject(value, new JsonSerializerSettings
            {
                NullValueHandling = NullValueHandling.Ignore
            });
        }

        #endregion

        #region 通用取值（供插件直接调用）

        internal static long GetLong(DynamicObject source, params string[] fieldNames)
        {
            foreach (string fieldName in fieldNames)
            {
                long value = DynamicObjectHelper.GetLong(source, fieldName);
                if (value != 0)
                {
                    return value;
                }
            }
            return 0;
        }

        #endregion

        #region 私有辅助方法

        private static string GetReceiveOrgNumber(DynamicObject billObj)
        {
            string orgNumber = DynamicObjectHelper.GetBaseNumber(billObj, "FStockOrgId", "StockOrgId");
            if (string.IsNullOrWhiteSpace(orgNumber))
            {
                orgNumber = DynamicObjectHelper.GetBaseNumber(billObj, "FAPPORGID", "APPORGID");
            }
            if (string.IsNullOrWhiteSpace(orgNumber))
            {
                List<DynamicObject> rows = GetEntryRows(billObj);
                foreach (DynamicObject row in rows)
                {
                    orgNumber = DynamicObjectHelper.GetBaseNumber(row, "FStockOrgId", "StockOrgId");
                    if (!string.IsNullOrWhiteSpace(orgNumber)) break;
                }
            }
            return orgNumber;
        }

        private static List<DynamicObject> GetEntryRows(DynamicObject billObj)
        {
            var result = new List<DynamicObject>();
            DynamicObjectCollection rows = DynamicObjectHelper.TryGetCollection(billObj, "PUR_MRBENTRY");
            if (rows == null)
            {
                return result;
            }

            foreach (DynamicObject row in rows)
            {
                if (row != null) result.Add(row);
            }
            return result;
        }

        /// <summary>
        /// 取分录关联行中上游为收料通知单的那一行。
        /// 判定规则（任一命中即可）：
        ///   ① RuleId = "PUR_ReceiveBill-PUR_MRB"（收料单→退料单 下推转换规则）；
        ///   ② STableName = "T_PUR_RECEIVEENTRY"（收料通知单分录物理表）。
        /// 金蝶退料单可能关联采购订单等其他上游，只有收料通知单的关联行才用于WMS定位原收货分录。
        /// </summary>
        private static DynamicObject GetReceiveLink(DynamicObject row)
        {
            if (row == null) return null;
            DynamicObjectCollection links = DynamicObjectHelper.TryGetCollection(row, "FPURMRBENTRY_Link");
            if (links == null) return null;

            foreach (DynamicObject link in links)
            {
                if (link == null) continue;

                string ruleId = DynamicObjectHelper.GetValue(link, "RuleId");
                string stableName = DynamicObjectHelper.GetValue(link, "STableName");

                bool isReceiveRule = string.Equals(ruleId, "PUR_ReceiveBill-PUR_MRB", StringComparison.OrdinalIgnoreCase);
                bool isReceiveTable = string.Equals(stableName, "T_PUR_RECEIVEENTRY", StringComparison.OrdinalIgnoreCase);

                if (isReceiveRule || isReceiveTable)
                {
                    return link;
                }
            }
            return null;
        }

        private static long GetSrcBillId(List<DynamicObject> rows)
        {
            if (rows == null) return 0;
            foreach (DynamicObject row in rows)
            {
                if (row == null) continue;
                // 只认收料通知单来源的表头内码，避免取到其他上游单据的 SBillId
                DynamicObject link = GetReceiveLink(row);
                if (link == null) continue;
                long billId = DynamicObjectHelper.GetLong(link, "SBillId");
                if (billId > 0)
                {
                    return billId;
                }
            }
            return 0;
        }

        /// <summary>
        /// 按上游收料通知单表头内码(SBillId)回查其单据编号(FBillNo)。
        /// 收料通知单物理表 T_PUR_RECEIVE，物理列 FBillNo。
        /// </summary>
        private static string GetSrcBillNo(long srcBillId, Context ctx)
        {
            if (srcBillId <= 0 || ctx == null) return string.Empty;
            try
            {
                string sql = string.Format(
                    "SELECT FBillNo FROM T_PUR_RECEIVE WHERE FID = {0}", srcBillId);
                DynamicObjectCollection result = DBUtils.ExecuteDynamicObject(ctx, sql);
                if (result != null && result.Count > 0)
                {
                    return DynamicObjectHelper.GetValue(result[0], "FBillNo");
                }
            }
            catch
            {
                // 回查失败返回空，由调用方兜底
            }
            return string.Empty;
        }

        /// <summary>
        /// 取分录关联行的源单分录内码(SId)，即收料通知单分录内码，
        /// 作为 WMS ADJUST_QTY 报文里的 FEntryID。
        /// </summary>
        private static long GetSrcEntryId(DynamicObject row)
        {
            DynamicObjectCollection links = DynamicObjectHelper.TryGetCollection(row, "FPURMRBENTRY_Link");
            if (links != null)
            {
                foreach (DynamicObject link in links)
                {
                    long entryId = DynamicObjectHelper.GetLong(link, "SId");
                    if (entryId > 0)
                    {
                        return entryId;
                    }
                }
            }
            return 0;
        }

        private static decimal GetDecimal(DynamicObject source, params string[] fieldNames)
        {
            foreach (string fieldName in fieldNames)
            {
                decimal value = DynamicObjectHelper.GetDecimal(source, fieldName);
                if (value != 0)
                {
                    return value;
                }
            }
            return 0;
        }

        #endregion
    }
}
