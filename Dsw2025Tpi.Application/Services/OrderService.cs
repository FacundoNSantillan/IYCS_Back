using Dsw2025Tpi.Application.Dtos;
using Dsw2025Tpi.Application.Exceptions;
using Dsw2025Tpi.Domain.Entities;
using Dsw2025Tpi.Domain.Interfaces;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;

namespace Dsw2025Tpi.Application.Services
{
    public class OrderService
    {
        private readonly IRepository _repository;

        public OrderService(IRepository repository)
        {
            _repository = repository;
        }

        public async Task<OrderModel.OrderResponse> CreateOrderAsync(OrderModel.OrderRequest request)
        {
            Guid finalCustomerId = Guid.Empty;
            Customer? user = null;

            if (!string.IsNullOrEmpty(request.UserName))
            {
                user = await _repository.First<Customer>(u => u.UserId == request.UserName);
                if (user != null) finalCustomerId = user.CustomerId;
            }
            else if (request.CustomerId.HasValue)
            {
                finalCustomerId = request.CustomerId.Value;
                user = await _repository.First<Customer>(u => u.CustomerId == finalCustomerId);
            }

            if (user == null)
                throw new BadRequestException($"No existe el cliente '{finalCustomerId}'");

            if (request.OrderItems == null || !request.OrderItems.Any())
                throw new BadRequestException("The order must have at least one item");

            decimal total = 0;
            var orderItems = new List<OrderItem>();
            var productNames = new Dictionary<Guid, string>();

            var validatedItems = new List<(OrderItemModel.Request Request, Product Product)>();
            var productsById = new Dictionary<Guid, Product>();
            var requestedQuantities = new Dictionary<Guid, int>();

            foreach (var item in request.OrderItems)
            {
                if (!productsById.TryGetValue(item.ProductId, out var product))
                {
                    product = await _repository.First<Product>(p => p.Id == item.ProductId);
                    if (product == null)
                        throw new BadRequestException($"Product {item.ProductId} not found");

                    if (!product.IsActive)
                        throw new BadRequestException($"El producto '{product.Name}' ya no está disponible.");

                    productsById[product.Id] = product;
                }

                var requestedQuantity = requestedQuantities.GetValueOrDefault(product.Id) + item.Quantity;

                if (product.StockQuantity < requestedQuantity)
                    throw new BadRequestException($"Insufficient stock for the product {product.Name}");

                requestedQuantities[product.Id] = requestedQuantity;
                productNames[product.Id] = product.Name;
                validatedItems.Add((item, product));
            }

            var order = new Order
            {
                CustomerId = finalCustomerId,
                Date = DateTime.Now,
                ShippingAddress = request.ShippingAddress,
                BillingAddress = request.BillingAddress,
                Note = request.Notes ?? "",
                Status = OrderStatus.Pending
            };

            await _repository.Add(order);

            foreach (var validatedItem in validatedItems)
            {
                var item = validatedItem.Request;
                var product = validatedItem.Product;

                decimal subTotal = product.CurrentUnitPrice * item.Quantity;
                total += subTotal;

                orderItems.Add(new OrderItem
                {
                    OrderId = order.Id,
                    ProductId = product.Id,
                    Quantity = item.Quantity,
                    UnitPrice = product.CurrentUnitPrice,
                    SubTotal = subTotal
                });

                product.StockQuantity -= item.Quantity;

                if (product.StockQuantity <= 0)
                {
                    product.StockQuantity = 0;
                    product.IsActive = false;
                }
                await _repository.Update(product);
            }

            order.TotalAmount = total;
            order.OrderItems = orderItems;
            await _repository.Update(order);

            return new OrderModel.OrderResponse(
                order.Id,
                order.Date,
                order.OrderItems.Select(i => new OrderItemModel.Response(
                    i.ProductId,
                    productNames.ContainsKey(i.ProductId) ? productNames[i.ProductId] : "Producto",
                    i.Quantity,
                    i.UnitPrice,
                    i.SubTotal
                )).ToList(),
                order.ShippingAddress,
                order.BillingAddress,
                order.Note,
                order.TotalAmount,
                order.Status.ToString(),
                order.Customer != null ? order.Customer.Name : "Cliente Simulado"
            );
        }

        public async Task<PagedModel.PagedResponse<OrderModel.OrderResponse>?> GetAllOrders(
            string? search,
            string? status = null,
            Guid? customer = null,
            int pageNumber = 1,
            int pageSize = 10)
        {
            if (_repository is null)
            {
                throw new NoContentException("There aren't orders in the Data Base.");
            }

            var predicate = BuildOrderFilter(search, status, customer);
            var allOrders = await _repository.GetFiltered<Order>(
                predicate,
                $"{nameof(Order.OrderItems)}",
                $"{nameof(Order.OrderItems)}.{nameof(OrderItem.Product)}",
                $"{nameof(Order.Customer)}"
            );

            var total = allOrders.Count();

            if (total == 0)
                return null;

            var pagedOrders = allOrders
                .OrderBy(o => o.Date)
                .Skip((pageNumber - 1) * pageSize)
                .Take(pageSize)
                .Select(ToResponse)
                .ToList();

            return new PagedModel.PagedResponse<OrderModel.OrderResponse>(
                pageNumber,
                pageSize,
                total,
                pagedOrders
            );
        }

        private static Expression<Func<Order, bool>> BuildOrderFilter(
            string? search,
            string? status,
            Guid? customer)
        {
            Expression<Func<Order, bool>> predicate = o => true;

            if (!string.IsNullOrWhiteSpace(status))
                predicate = Combine(predicate, o => o.Status.ToString() == status, Expression.AndAlso);

            if (customer.HasValue)
            {
                var customerId = customer.Value;
                predicate = Combine(predicate, o => o.CustomerId == customerId, Expression.AndAlso);
            }

            var term = NormalizeSearch(search);
            if (term is not null)
            {
                var textFilter = Combine(MatchesCustomerOrId(term), MatchesAddressesOrNote(term), Expression.OrElse);
                var searchFilter = Combine(textFilter, MatchesProducts(term), Expression.OrElse);
                predicate = Combine(predicate, searchFilter, Expression.AndAlso);
            }

            return predicate;
        }

        private static Expression<Func<Order, bool>> MatchesCustomerOrId(string term) =>
            o => o.Id.ToString().ToLower().Contains(term) ||
                 (o.Customer != null && o.Customer.Name != null && o.Customer.Name.ToLower().Contains(term));

        private static Expression<Func<Order, bool>> MatchesAddressesOrNote(string term) =>
            o => (!string.IsNullOrEmpty(o.ShippingAddress) && o.ShippingAddress.ToLower().Contains(term)) ||
                 (!string.IsNullOrEmpty(o.BillingAddress) && o.BillingAddress.ToLower().Contains(term)) ||
                 (!string.IsNullOrEmpty(o.Note) && o.Note.ToLower().Contains(term));

        private static Expression<Func<Order, bool>> MatchesProducts(string term) =>
            o => o.OrderItems.Any(item =>
                item.Product != null && (
                    (!string.IsNullOrEmpty(item.Product.Name) && item.Product.Name.ToLower().Contains(term)) ||
                    (!string.IsNullOrEmpty(item.Product.Sku) && item.Product.Sku.ToLower().Contains(term))
                ));

        private static Expression<Func<Order, bool>> Combine(
            Expression<Func<Order, bool>> left,
            Expression<Func<Order, bool>> right,
            Func<Expression, Expression, BinaryExpression> merge)
        {
            var parameter = Expression.Parameter(typeof(Order), "o");
            var leftBody = new ParameterReplacer(left.Parameters[0], parameter).Visit(left.Body)!;
            var rightBody = new ParameterReplacer(right.Parameters[0], parameter).Visit(right.Body)!;
            return Expression.Lambda<Func<Order, bool>>(merge(leftBody, rightBody), parameter);
        }

        private sealed class ParameterReplacer : ExpressionVisitor
        {
            private readonly ParameterExpression _source;
            private readonly ParameterExpression _target;

            public ParameterReplacer(ParameterExpression source, ParameterExpression target)
            {
                _source = source;
                _target = target;
            }

            protected override Expression VisitParameter(ParameterExpression node) =>
                node == _source ? _target : base.VisitParameter(node);
        }

        private static string? NormalizeSearch(string? search) =>
            string.IsNullOrWhiteSpace(search) ? null : search.Trim().ToLower();

        private static OrderModel.OrderResponse ToResponse(Order o) =>
            new(
                o.Id,
                o.Date,
                o.OrderItems.Select(item => new OrderItemModel.Response(
                    item.ProductId,
                    item.Product.Name,
                    item.Quantity,
                    item.UnitPrice,
                    item.SubTotal = item.Quantity * item.UnitPrice
                )).ToList(),
                o.ShippingAddress ?? "Sin dirección.",
                o.BillingAddress ?? "Sin dirección.",
                o.Note!,
                o.OrderItems.Sum(item => item.Quantity * item.UnitPrice),
                o.Status.ToString(),
                o.Customer != null ? o.Customer.Name : "Cliente Simulado"
            );

        public async Task<OrderModel.OrderResponse?> GetOrderById(Guid id)
        {
            if (id == Guid.Empty || _repository is null)
            {
                throw new NotFoundException("There isn't a order with the provided ID.");
            }

            var order = await _repository.GetById<Order>(id, nameof(Order.OrderItems), $"{nameof(Order.OrderItems)}.{nameof(OrderItem.Product)}");

            if (order is null)
            {
                throw new NotFoundException("There isn't a order in the Data Base.");
            }

            return new OrderModel.OrderResponse(
                order.Id,
                order.Date,
                order.OrderItems.Select(item => new OrderItemModel.Response(
                    item.ProductId,
                    item.Product.Name,
                    item.Quantity,
                    item.UnitPrice,
                    item.SubTotal = item.Quantity * item.UnitPrice
                )).ToList(),
                order.ShippingAddress,
                order.BillingAddress,
                order.Note!,
                order.OrderItems.Sum(item => item.Quantity * item.UnitPrice),
                order.Status.ToString(),
                order.Customer != null ? order.Customer.Name : "Cliente Simulado"
            );
        }

        public async Task<UpdateOrderStatusModel.UpdateOrderStatusResponse?> UpdateOrderStatus(Guid id, UpdateOrderStatusModel.UpdateOrderStatusRequest request)
        {
            if (id == Guid.Empty || _repository is null)
            {
                throw new NotFoundException("There isn't a order with the provided ID.");
            }

            if (string.IsNullOrWhiteSpace(request.Status.ToString()))
                throw new BadRequestException("The Status is obligatory");

            var order = await _repository.GetById<Order>(id);

            order.Status = request.Status;

            var orderUpdate = await _repository.Update(order);

            return new UpdateOrderStatusModel.UpdateOrderStatusResponse(
                orderUpdate.Id,
                orderUpdate.Status
            );
        }
    }
}
