// DT01 TechShop — Nguyễn Văn Hiệp — MSSV 2410900035 — K24CNT1
//
// Kiểm thử hai yêu cầu:
//   1. Tính tiền và kiểm tra tồn kho ở PHÍA MÁY CHỦ
//   2. Xử lý TRANH CHẤP khi hai khách mua cùng sản phẩm cuối cùng (concurrency token)
//
// Cơ chế bảo vệ trong CheckoutService có HAI lớp độc lập:
//   Lớp 1 — Transaction + kiểm tra tồn kho BÊN TRONG transaction.
//            Khách thứ hai phải chờ (khoá ghi) rồi đọc lại dữ liệu đã đổi,
//            nên thấy tồn kho mới và bị chặn.
//   Lớp 2 — RowVersion ([Timestamp] trên Product). Nếu dữ liệu bị đổi giữa lúc
//            đọc và lúc ghi, EF sinh UPDATE ... WHERE Id=@id AND RowVersion=@cu;
//            không khớp dòng nào thì ném DbUpdateConcurrencyException thay vì ghi đè.
//
// Mỗi test chạy trên một CSDL SQLite :memory: riêng, không chia sẻ trạng thái.
using Microsoft.EntityFrameworkCore;
using TechShop.Models;
using TechShop.Services;
using Xunit;

namespace TechShop.UnitTests;

public class CheckoutConcurrencyTests
{
    // =====================================================================
    // NHÓM 1 — TÍNH TIỀN PHÍA MÁY CHỦ
    // Không một con số tiền nào từ trình duyệt được tin dùng.
    // =====================================================================

    [Fact]
    public async Task Gia_tien_duoc_tinh_tu_co_so_du_lieu_khong_tu_trinh_duyet()
    {
        await using var fx = await SqliteShopFixture.CreateAsync();
        decimal giaBan;
        await using (var db = fx.NewDb())
            giaBan = (await db.Products.SingleAsync()).EffectivePrice;

        var result = await new CheckoutService(fx.NewDb()).PlaceAsync(fx.Command());
        Assert.True(result.Success);

        await using var check = fx.NewDb();
        var order = await check.Orders.SingleAsync();
        var subtotal = giaBan * 2;                                        // mua 2 sản phẩm
        var discount = decimal.Round(subtotal * 10 / 100m, 0, MidpointRounding.AwayFromZero);
        var shipping = subtotal >= 10_000_000m ? 0m : 30_000m;

        Assert.Equal(subtotal, order.Subtotal);
        Assert.Equal(discount, order.Discount);
        Assert.Equal(shipping, order.ShippingFee);
        Assert.Equal(subtotal - discount + shipping, order.Total);
    }

    [Fact]
    public async Task Don_gia_luu_lai_dung_gia_tai_thoi_diem_mua()
    {
        await using var fx = await SqliteShopFixture.CreateAsync();
        decimal giaLucMua;
        await using (var db = fx.NewDb())
        {
            giaLucMua = (await db.Products.SingleAsync()).EffectivePrice;
            await new CheckoutService(db).PlaceAsync(fx.Command());
        }

        // Admin đổi giá SAU khi khách đã đặt hàng xong
        await using (var admin = fx.NewDb())
        {
            var p = await admin.Products.SingleAsync();
            p.Price = 9_999_000m;
            await admin.SaveChangesAsync();
        }

        await using var check = fx.NewDb();
        var item = (await check.Orders.Include(x => x.Items).SingleAsync()).Items.Single();
        // Đơn giá phải đóng băng tại thời điểm mua, không chạy theo giá mới
        Assert.Equal(giaLucMua, item.UnitPrice);
        Assert.NotEqual(9_999_000m, item.UnitPrice);
    }

    [Fact]
    public async Task Mien_phi_van_chuyen_khi_tong_tien_dat_nguong()
    {
        await using var fx = await SqliteShopFixture.CreateAsync();
        await using (var setup = fx.NewDb())
        {
            (await setup.Products.SingleAsync()).Price = 6_000_000m;   // 2 x 6 triệu = 12 triệu
            await setup.SaveChangesAsync();
        }
        await using (var db = fx.NewDb())
            Assert.True((await new CheckoutService(db).PlaceAsync(fx.Command())).Success);

        await using var check = fx.NewDb();
        Assert.Equal(0m, (await check.Orders.SingleAsync()).ShippingFee);
    }

    [Fact]
    public async Task Tinh_tien_van_dung_khi_khong_dung_ma_giam_gia()
    {
        await using var fx = await SqliteShopFixture.CreateAsync();
        decimal giaBan;
        await using (var db = fx.NewDb())
            giaBan = (await db.Products.SingleAsync()).EffectivePrice;

        var noCoupon = new CheckoutCommand(fx.UserId, Guid.NewGuid(), "Test buyer", "0900000000",
            "123 Test street", new[] { new CartLine(fx.ProductId, 1) }, null);
        await using (var db = fx.NewDb())
            Assert.True((await new CheckoutService(db).PlaceAsync(noCoupon)).Success);

        await using var check = fx.NewDb();
        var order = await check.Orders.SingleAsync();
        Assert.Equal(giaBan, order.Subtotal);
        Assert.Equal(0m, order.Discount);
        Assert.Equal(giaBan + 30_000m, order.Total);
    }

    [Fact]
    public async Task Khong_cho_dat_vuot_ton_kho()
    {
        await using var fx = await SqliteShopFixture.CreateAsync();
        int stock;
        await using (var db = fx.NewDb())
            stock = (await db.Products.SingleAsync()).Stock;

        var vuotKho = new CheckoutCommand(fx.UserId, Guid.NewGuid(), "Test buyer", "0900000000",
            "123 Test street", new[] { new CartLine(fx.ProductId, stock + 1) }, null);

        await using var db2 = fx.NewDb();
        var result = await new CheckoutService(db2).PlaceAsync(vuotKho);

        Assert.False(result.Success);
        Assert.Contains("tồn kho", result.Message, StringComparison.OrdinalIgnoreCase);

        await using var check = fx.NewDb();
        Assert.Empty(await check.Orders.ToListAsync());
        Assert.Equal(stock, (await check.Products.SingleAsync()).Stock);
    }

    [Fact]
    public async Task Khong_cho_so_luong_am_hoac_bang_khong()
    {
        await using var fx = await SqliteShopFixture.CreateAsync();
        foreach (var qty in new[] { 0, -1 })
        {
            var bad = new CheckoutCommand(fx.UserId, Guid.NewGuid(), "Test buyer", "0900000000",
                "123 Test street", new[] { new CartLine(fx.ProductId, qty) }, null);
            await using var db = fx.NewDb();
            var r = await new CheckoutService(db).PlaceAsync(bad);
            Assert.False(r.Success);
        }

        await using var check = fx.NewDb();
        Assert.Empty(await check.Orders.ToListAsync());
        Assert.Equal(5, (await check.Products.SingleAsync()).Stock);
    }

    // =====================================================================
    // NHÓM 2 — TRANH CHẤP: HAI KHÁCH CÙNG MUA SẢN PHẨM CUỐI CÙNG
    // =====================================================================

    [Fact]
    public async Task Hai_khach_mua_san_pham_cuoi_chi_mot_don_thanh_cong()
    {
        await using var fx = await SqliteShopFixture.CreateAsync();
        // Thu tồn kho về đúng 1 — còn một sản phẩm cuối cùng
        await using (var setup = fx.NewDb())
        {
            (await setup.Products.SingleAsync()).Stock = 1;
            await setup.SaveChangesAsync();
        }

        // Khách thứ nhất mua mất sản phẩm cuối (mua đúng 1, không dùng fx.Command vì lệnh đó mua 2)
        await using (var first = fx.NewDb())
        {
            var r1 = await new CheckoutService(first).PlaceAsync(
                new CheckoutCommand(fx.UserId, Guid.NewGuid(), "Khach mot", "0900000001",
                    "123 Test street", new[] { new CartLine(fx.ProductId, 1) }, null));
            Assert.True(r1.Success);
        }

        // Khách thứ hai cố mua cùng sản phẩm đó
        await using (var second = fx.NewDb())
        {
            var r2 = await new CheckoutService(second).PlaceAsync(
                new CheckoutCommand(fx.OtherUserId, Guid.NewGuid(), "Khach hai", "0900000002",
                    "789 Test street", new[] { new CartLine(fx.ProductId, 1) }, null));
            Assert.False(r2.Success);
            Assert.Contains("tồn kho", r2.Message, StringComparison.OrdinalIgnoreCase);
        }

        await using var check = fx.NewDb();
        Assert.Single(await check.Orders.ToListAsync());                  // chỉ đơn của khách thứ nhất
        Assert.Equal(0, (await check.Products.SingleAsync()).Stock);      // tồn kho về 0, không âm
    }

    [Fact]
    public async Task Khong_tao_don_do_dang_khi_tranh_chap_that_bai()
    {
        await using var fx = await SqliteShopFixture.CreateAsync();
        await using (var setup = fx.NewDb())
        {
            (await setup.Products.SingleAsync()).Stock = 1;
            await setup.SaveChangesAsync();
        }
        await using (var first = fx.NewDb())
            await new CheckoutService(first).PlaceAsync(
                new CheckoutCommand(fx.UserId, Guid.NewGuid(), "Khach mot", "0900000001",
                    "123 Test street", new[] { new CartLine(fx.ProductId, 1) }, null));

        await using (var second = fx.NewDb())
        {
            var r = await new CheckoutService(second).PlaceAsync(
                new CheckoutCommand(fx.OtherUserId, Guid.NewGuid(), "Khach hai", "0900000002",
                    "789 Test street", new[] { new CartLine(fx.ProductId, 1) }, null));
            Assert.False(r.Success);
        }

        await using var check = fx.NewDb();
        // Không có Order mồ côi, không có OrderItem mồ côi của người thua cuộc
        Assert.Equal(1, await check.Orders.CountAsync());
        Assert.Equal(1, await check.OrderItems.CountAsync());
    }

    // =====================================================================
    // NHÓM 3 — CONCURRENCY TOKEN (RowVersion) — lớp bảo vệ thứ hai
    // =====================================================================

    [Fact]
    public async Task RowVersion_cu_bi_tu_choi_khi_cap_nhat_san_pham()
    {
        await using var fx = await SqliteShopFixture.CreateAsync();
        byte[] versionCu;
        await using (var db = fx.NewDb())
            versionCu = (await db.Products.SingleAsync()).RowVersion;

        // Người thứ nhất cập nhật thành công -> RowVersion đổi giá trị
        await using (var db = fx.NewDb())
        {
            var p = await db.Products.SingleAsync();
            p.Stock = 10;
            await db.SaveChangesAsync();
        }

        // Người thứ hai vẫn giữ RowVersion cũ -> EF sinh UPDATE ... WHERE RowVersion = @cu
        // không khớp dòng nào -> ném DbUpdateConcurrencyException, KHÔNG ghi đè
        await using (var db = fx.NewDb())
        {
            var p = await db.Products.SingleAsync();
            db.Entry(p).Property(x => x.RowVersion).OriginalValue = versionCu;
            p.Stock = 20;
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => db.SaveChangesAsync());
        }

        await using var check = fx.NewDb();
        Assert.Equal(10, (await check.Products.SingleAsync()).Stock);      // giữ giá trị người thứ nhất
    }

    [Fact]
    public async Task RowVersion_doi_gia_tri_sau_moi_lan_ghi()
    {
        await using var fx = await SqliteShopFixture.CreateAsync();
        byte[] lan1;
        await using (var db = fx.NewDb())
            lan1 = (await db.Products.SingleAsync()).RowVersion;

        await using (var db = fx.NewDb())
        {
            var p = await db.Products.SingleAsync();
            p.Stock = 7;
            await db.SaveChangesAsync();
        }

        await using var check = fx.NewDb();
        var lan2 = (await check.Products.SingleAsync()).RowVersion;
        Assert.NotEqual(Convert.ToBase64String(lan1), Convert.ToBase64String(lan2));
    }

    [Fact]
    public async Task Ban_hang_dong_thoi_that_bai_thi_khong_tru_kho_hai_lan()
    {
        await using var fx = await SqliteShopFixture.CreateAsync();
        await using (var setup = fx.NewDb())
        {
            (await setup.Products.SingleAsync()).Stock = 3;
            await setup.SaveChangesAsync();
        }

        // Khách 1 mua 2 sản phẩm
        await using (var db = fx.NewDb())
            Assert.True((await new CheckoutService(db).PlaceAsync(
                new CheckoutCommand(fx.UserId, Guid.NewGuid(), "Khach mot", "0900000001",
                    "123 Test street", new[] { new CartLine(fx.ProductId, 2) }, null))).Success);

        // Khách 2 mua 2 sản phẩm khi chỉ còn 1 -> thất bại, kho phải giữ nguyên 1
        await using (var db = fx.NewDb())
            Assert.False((await new CheckoutService(db).PlaceAsync(
                new CheckoutCommand(fx.OtherUserId, Guid.NewGuid(), "Khach hai", "0900000002",
                    "789 Test street", new[] { new CartLine(fx.ProductId, 2) }, null))).Success);

        await using var check = fx.NewDb();
        Assert.Equal(1, (await check.Products.SingleAsync()).Stock);
        Assert.Single(await check.Orders.ToListAsync());
    }

    // =====================================================================
    // NHÓM 4 — CHỐNG TRÙNG LẶP VÀ HOÀN KHO
    // =====================================================================

    [Fact]
    public async Task Gui_lap_yeu_cau_dat_hang_khong_tao_don_thu_hai()
    {
        await using var fx = await SqliteShopFixture.CreateAsync();
        var command = fx.Command();

        int firstId;
        await using (var db = fx.NewDb())
            firstId = (await new CheckoutService(db).PlaceAsync(command)).OrderId!.Value;

        // Bấm nút hai lần / mạng chậm gửi lại cùng IdempotencyKey
        await using (var db = fx.NewDb())
        {
            var second = await new CheckoutService(db).PlaceAsync(command);
            Assert.True(second.Success);
            Assert.Equal(firstId, second.OrderId);      // trả lại đơn cũ, không tạo mới
        }

        await using var check = fx.NewDb();
        Assert.Single(await check.Orders.ToListAsync());
        Assert.Equal(3, (await check.Products.SingleAsync()).Stock);       // chỉ trừ kho một lần
    }

    [Fact]
    public async Task Khong_hoan_kho_hai_lan_khi_don_bi_huy_lap()
    {
        await using var fx = await SqliteShopFixture.CreateAsync();
        int orderId;
        await using (var db = fx.NewDb())
            orderId = (await new CheckoutService(db).PlaceAsync(fx.Command())).OrderId!.Value;

        await using (var db = fx.NewDb())
            Assert.True((await new OrderService(db).ChangeAsync(orderId, OrderStates.Cancelled, fx.UserId, false)).Success);

        await using (var db = fx.NewDb())
        {
            var second = await new OrderService(db).ChangeAsync(orderId, OrderStates.Cancelled, fx.UserId, false);
            Assert.False(second.Success);
            Assert.Contains("hoàn kho", second.Message);
        }

        await using var check = fx.NewDb();
        Assert.Equal(5, (await check.Products.SingleAsync()).Stock);      // về đúng ban đầu, không phải 7
    }
}
